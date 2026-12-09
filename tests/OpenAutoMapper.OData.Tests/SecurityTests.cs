using FluentAssertions;
using OpenAutoMapper.OData.Language;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// RO3: client values only ever travel as parameters, and identifiers come only from metadata, so composed SQL never
/// contains client text. RO4/D8: limits, and random input yields only <see cref="ODataException"/>.
/// </summary>
public class SecurityTests
{
    private const string Marker = "INJ3CTED";

    public static TheoryData<string> Hostile => new()
    {
        Marker + "' OR 1=1 --",
        Marker + "'); DROP TABLE orders; --",
        Marker + "/* comment */",
        Marker + "\\'\"]]`$1@p1",
        Marker + "%_[^]",
        Marker + "😀é☃",
        Marker + new string('x', 3000),
    };

    private static IEnumerable<string> Statements(string query)
    {
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            var (sql, parameters) = Composer.Sql(src.All(Composer.Query<TOrder>(query, limits: new ODataLimits { MaxQueryLength = 100_000 })));
            yield return sql;
            parameters.Should().Contain(p => !p.Parameter.IsBaseParameter && p.Parameter.Value.Str != null && p.Parameter.Value.Str.Contains(Marker, StringComparison.Ordinal),
                "the client value travels as a parameter");
        }
    }

    [Theory]
    [MemberData(nameof(Hostile))]
    public void Client_literals_never_appear_in_composed_SQL(string value)
    {
        var quoted = "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        foreach (var filter in new[]
        {
            $"Name eq {quoted}",
            $"contains(Note,{quoted})",
            $"startswith(tolower(Name),{quoted})",
            $"Note in ('a',{quoted})",
            $"concat(Name,{quoted}) ne {quoted}",
            $"indexof(Name,{quoted}) eq 1",
            $"Lines/any(l: l/Id eq 1) and Name ne {quoted}",
        })
        {
            foreach (var sql in Statements("$select=Id&$filter=" + filter))
            {
                sql.Should().NotContain(Marker);
            }
        }

        foreach (var sql in Statements("$select=Id&$filter=Name eq @v&@v=" + quoted))
        {
            sql.Should().NotContain(Marker);
        }

        foreach (var sql in Statements("$select=Id&$expand=Lines($filter=Qty gt 1;$expand=Product($select=Name))&$filter=Name ne " + quoted))
        {
            sql.Should().NotContain(Marker);
        }
    }

    [Fact]
    public void Client_chosen_identifiers_never_appear_in_composed_SQL()
    {
        // $apply aliases, lambda variables and parameter alias names are client text too: the SQL uses its own names.
        var queries = new[]
        {
            $"$apply=groupby((Status),aggregate(Total with sum as {Marker}A,$count as {Marker}B))&$filter={Marker}B gt 1&$orderby={Marker}A desc",
            $"$select=Id&$filter=Lines/any({Marker.ToLowerInvariant()}: {Marker.ToLowerInvariant()}/Qty gt 1)",
            $"$select=Id&$filter=Total gt @{Marker}&@{Marker}=5",
            "$select=Id&$top=7&$skip=13",
        };
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            foreach (var query in queries)
            {
                var (sql, _) = Composer.Sql(src.All(Composer.Query<TOrder>(query)));
                sql.Should().NotContainEquivalentOf(Marker);
                sql.Should().NotContain("13").And.NotContain(" 7 ");   // $top/$skip are parameters too
            }
        }
    }

    [Fact]
    public void Keys_are_parameters()
    {
        var (sql, ps) = Composer.Sql(Sources.SqlServer.All(Composer.Query<TOrder>("", ODataRequestKind.Entity, "424242")));
        sql.Should().NotContain("424242");
        ps.Should().Contain(p => p.Parameter.Value.I64 == 424242);
    }

    [Theory]
    [InlineData("$top=101", "$top must not exceed 100.")]
    [InlineData("$expand=Lines($top=101)", "$expand(Lines)/$top must not exceed 100.")]
    [InlineData("$expand=Customer($expand=Orders($expand=Lines))", "$expand is limited to depth 2.")]
    public void Limits_are_400s(string query, string message)
    {
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>(query));
        (e.Status, e.Code, e.Message).Should().Be((400, "LimitExceeded", message));
    }

    [Fact]
    public void Orderby_has_at_most_one_key_per_member()
    {
        // No key limit of its own: a member already sorted on is ignored, so the member table bounds $orderby. Here
        // every member 20 times, in upper case and descending too: the first key of each member decides.
        var members = ODataEntityType.Of<TOrder>().Members.Select(m => m.Name).ToArray();
        var keys = Enumerable.Repeat(members.Select(m => m + "," + m.ToUpperInvariant() + " desc"), 20).SelectMany(k => k);
        var plan = Composer.Query<TOrder>("$orderby=" + string.Join(",", keys)).Plan;
        plan.OrderBy.Select(k => (k.Member.Name, k.Descending)).Should().Equal(members.Select(m => (m, false)));
        Composer.Sql(Sources.Postgres.All(Composer.Query<TOrder>("$select=Id&$orderby=" + string.Join(",", keys)))).Sql
            .Split(" ORDER BY ")[1].Split(", ").Should().HaveCount(members.Length);

        // Within $expand too, and an unknown member is a 400 wherever it appears.
        Composer.Query<TOrder>("$expand=Lines($orderby=Qty desc,Qty,QTY,Id,qty desc,ID)").Plan.Expand.Single().OrderBy
            .Select(k => (k.Member.Name, k.Descending)).Should().Equal(("Qty", true), ("Id", false));
        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$orderby=" + string.Join(",", members) + ",Foo"));
        (e.Status, e.Code, e.Target).Should().Be((400, "UnknownProperty", "$orderby"));
    }

    [Fact]
    public void Apply_aggregates_their_aliases_and_orderby_keys_count_against_the_node_budget()
    {
        // Security review round 3, F4: after $apply the client names the output members, so one key per member didn't bound
        // $orderby: groupby((Id),aggregate($count as a0,…,a124))&$orderby=a0,…,a124 sorted on 126 keys (2 s on 1M rows).
        var aliases = Enumerable.Range(0, 125).Select(i => "a" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        string Apply(int n) => "$apply=groupby((Id),aggregate(" + string.Join(",", aliases.Take(n).Select(a => "$count as " + a)) + "))";
        string OrderBy(int n) => "&$orderby=" + string.Join(",", aliases.Take(n));

        var e = Assert.Throws<ODataException>(() => Composer.Query<TOrder>(Apply(125) + OrderBy(125)));
        (e.Status, e.Code, e.Target).Should().Be((400, "LimitExceeded", "$apply"));
        e.Message.Should().StartWith("The request's expressions have more than 100 nodes in all (MaxNodeCount covers $filter, $apply, $orderby, $expand and parameter aliases together)");

        // An aggregate is two nodes (its expression and its alias), a $orderby key one: 34 aggregates and 32 keys are 100.
        Composer.Query<TOrder>(Apply(34) + OrderBy(32)).Plan.OrderBy.Should().HaveCount(32);
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(Apply(34) + OrderBy(33))).Target.Should().Be("$orderby");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(Apply(51))).Target.Should().Be("$apply");

        // A member named again is still free (it adds no key), so an entity set's $orderby stays bounded by its members.
        Composer.Query<TOrder>(Apply(34) + OrderBy(32) + "," + string.Join(",", Enumerable.Repeat("a0", 50))).Plan.OrderBy.Should().HaveCount(32);
    }

    [Fact]
    public void Expression_size_and_nesting_are_bounded()
    {
        var wide = "$filter=" + string.Join(" or ", Enumerable.Range(0, 60).Select(i => "Id eq " + i));
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(wide)).Message.Should().StartWith("The request's expressions have more than 100 nodes in all");
        var inList = "$filter=Id in (" + string.Join(",", Enumerable.Range(0, 101)) + ")";
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(inList)).Code.Should().Be("LimitExceeded");
        var nested = "$filter=Lines/any(a: a/Product/any())";
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(nested)).Code.Should().Be("NotSupported");

        // Even with a generous node limit, nesting is bounded (no stack exhaustion).
        var generous = new ODataLimits { MaxNodeCount = 100_000, MaxQueryLength = 1_000_000 };
        var deep = "$filter=" + new string('(', 5000) + "Id eq 1" + new string(')', 5000);
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(deep, limits: generous)).Message.Should().StartWith("The expression is nested more than 64 levels deep");
        var nots = "$filter=" + string.Concat(Enumerable.Repeat("not ", 5000)) + "Active";
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(nots, limits: generous)).Code.Should().Be("LimitExceeded");
        var minus = "$filter=" + string.Concat(Enumerable.Repeat("- ", 5000)) + "Id eq 1";
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>(minus, limits: generous)).Code.Should().Be("LimitExceeded");
    }

    [Fact]
    public void Limits_can_be_changed_per_entity_set()
    {
        var limits = new ODataLimits { MaxTop = 10, MaxNodeCount = 4, MaxAnyAllDepth = 1, MaxExpansionDepth = 1 };
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$top=11", limits: limits)).Code.Should().Be("LimitExceeded");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=Id in (1,2,3)", limits: limits)).Code.Should().Be("LimitExceeded");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$expand=Lines($expand=Product)", limits: limits)).Code.Should().Be("LimitExceeded");
        Composer.Query<TOrder>("$top=10&$filter=Lines/any(l: l/Qty gt 1)", limits: limits);
    }

    private static readonly string[] _seeds =
    [
        "$filter=Total gt 100 and contains(Name,'a') or not(Note eq null)",
        "$filter=Lines/any(l: l/Qty gt 5) and Created lt 2026-01-01T00:00:00Z",
        "$filter=Status in ('New','Paid') and tolower(Note) ne 'us' and Flags has 'Gift,Express'",
        "$filter=length(trim(concat(Note,Name))) gt indexof(Name,'a') and substring(Name,1,2) eq 'x' and -Total lt Id mod 3",
        "$filter=year(Created) eq 2026 and hour(At) lt 12 and date(Created) ge Day and time(Stamp) lt 06:00:00 and round(Ratio) eq 3",
        "$filter=Uid eq 01234567-89ab-cdef-0123-456789abcdef and Active and Score ge 1.5e0 and Small eq 2 and Big gt 9000000000",
        "$filter=Total gt @x and Status eq @s&@x=5&@s='Paid'",
        "$apply=filter(Total gt 10)/groupby((Status,Active),aggregate(Total with sum as S,Day with min as D,$count as C))&$filter=C gt 1&$orderby=S desc",
        "$expand=Lines($filter=Qty gt 3;$orderby=Qty desc;$top=2;$skip=1;$select=Id;$count=true;$expand=Product($select=Name)),Customer($select=Name)",
        "$orderby=Note desc,Total,Id&$select=Id,Total,Note&$top=5&$skip=2&$count=true",
    ];

    private static readonly string[] _alphabet =
    [
        "(", ")", "'", ",", "/", ":", ";", "$", " ", "=", "-", "+", ".", "0", "1", "9", "a", "z", "Z", "@", "&", "*", "\\", "%", "_", "[", "]", "\"",
        "é", "😀", "\t", "\u0001", "eq", "and", "or", "not", "null", "''", "any(", "Lines/", "add", "mod", "has", "in", "@x", "length(", "2026-01-01",
        "12:00:00", "1e9", "Test.TStatus'", "$expand=", "$filter=", "$apply=", "groupby((", "aggregate(", " with ", " as ", "$count", "9999999999999999999999",
    ];

    [Fact]
    public void Random_input_yields_only_OData_exceptions()
    {
        var rnd = new Random(20261208);
        var failures = new List<string>();
        for (var n = 0; n < 20_000; n++)
        {
            string query;
            if (n % 10 == 0)
            {
                query = string.Concat(Enumerable.Range(0, rnd.Next(1, 40)).Select(_ => _alphabet[rnd.Next(_alphabet.Length)]));
            }
            else
            {
                var s = new List<string>(_seeds[rnd.Next(_seeds.Length)].Select(c => c.ToString()));
                for (var k = rnd.Next(1, 5); k > 0; k--)
                {
                    var i = rnd.Next(s.Count + 1);
                    switch (rnd.Next(3))
                    {
                        case 0 when s.Count > 0:
                            s.RemoveAt(Math.Min(i, s.Count - 1));
                            break;
                        case 1:
                            s.Insert(i, _alphabet[rnd.Next(_alphabet.Length)]);
                            break;
                        default:
                            if (s.Count > 0)
                            {
                                s[Math.Min(i, s.Count - 1)] = _alphabet[rnd.Next(_alphabet.Length)];
                            }

                            break;
                    }
                }

                query = string.Concat(s);
            }

            try
            {
                var kind = n % 7 == 0 ? ODataRequestKind.Count : ODataRequestKind.Collection;
                foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
                {
                    var q = Composer.Query<TOrder>(query, kind);
                    Composer.Sql(src.All(q));
                    Composer.Sql(src.All(q), pageSize: 3);
                }
            }
            catch (ODataException e) when (e.Status is 400 or 501)
            {
            }
#pragma warning disable CA1031 // The property under test: anything else is a failure to report.
            catch (Exception e)
#pragma warning restore CA1031
            {
                failures.Add($"{e.GetType().Name}: {e.Message} <- {query}");
            }
        }

        failures.Should().BeEmpty();
    }
}
