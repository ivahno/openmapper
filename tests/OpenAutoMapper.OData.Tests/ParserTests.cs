using FluentAssertions;
using OpenAutoMapper.OData.Language;
using OpenAutoMapper.Sql.Composition;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>The query language: one test per grammar rule, literal kind and error position (ADR 0004 D6).</summary>
public class ParserTests
{
    private static ODataQueryPlan Plan(string query) => Composer.Query<TOrder>(query).Plan;

    private static Expr Filter(string filter) => Plan("$filter=" + filter).Filter!;

    private static ODataException Error(string query) => Assert.Throws<ODataException>(() => Plan(query));

    [Theory]
    [InlineData("$filter=Name eq 'abc", "Unterminated string literal (position 8).")]
    [InlineData("$filter=Name eq 'a'b", "Unexpected 'b' (position 11).")]
    [InlineData("$filter=Id eq 1 and", "Expected an operand (position 11).")]
    [InlineData("$filter=Id eq 1)", "Unexpected ')' (position 7).")]
    [InlineData("$filter=Id eq @", "Expected a parameter alias name after '@' (position 6).")]
    [InlineData("$filter=Id eq 1.", "Invalid decimal literal (position 6).")]
    [InlineData("$filter=Id eq 12x", "Invalid numeric literal '12x' (position 6).")]
    [InlineData("$filter=Created gt 2025-13-01T00:00:00Z", "Invalid Edm.DateTimeOffset literal '2025-13-01T00:00:00Z' (expected e.g. 2026-01-02T03:04:05Z; encode '+' as %2B) (position 11).")]
    [InlineData("$filter=Day eq 2025-02-30", "Invalid Edm.Date literal '2025-02-30' (position 7).")]
    [InlineData("$filter=At eq 24:00:00", "Invalid Edm.TimeOfDay literal '24:00:00' (expected e.g. 13:20:00) (position 6).")]
    [InlineData("$filter=Id eq 1 eq 2", "Unexpected 'eq' (position 8).")]
    [InlineData("$filter=Id in 1", "Expected '(' after in (position 6).")]
    [InlineData("$orderby=Id,", "Expected a property name (position 3).")]
    public void Syntax_errors_name_the_position(string query, string message)
    {
        var e = Error(query);
        e.Status.Should().Be(400);
        e.Message.Should().Be(message);
    }

    [Fact]
    public void Parse_reads_a_query_string_as_Request_Query_does_a_plus_is_a_space()
    {
        // It kept '+' as '+', so "$filter=Name+eq+'x'" from a form or a browser was a syntax error.
        var plan = ODataQuery.Parse<TOrder>("?%24filter=Name+eq+'a+b%2Bc'&$select=Id,+Name").Plan;
        ((LiteralExpr)((CompareExpr)plan.Filter!).Right).Value!.Value.Str.Should().Be("a b+c");
        plan.Select.Select(m => m.Name).Should().Equal("Id", "Name");
    }

    [Fact]
    public void Control_characters_are_rejected_with_their_code_point()
    {
        Error("$filter=Name eq 'a\u0001'").Message.Should().Be("Control character U+0001 is not allowed in a string literal (position 8).");
        Error("$filter=Id eq 1\u0007").Message.Should().Be("Control character U+0007 is not allowed (position 7).");
        Error("$filter=Id eq 1&x=\0").Code.Should().Be("InvalidLiteral");
    }

    [Fact]
    public void Literals_of_every_kind_get_their_value_kind()
    {
        ValueKind KindOf(string literal) => ((LiteralExpr)((CompareExpr)Filter("Id eq " + literal)).Right).Value!.Value.Kind;
        ValueKind RightOf(string filter) => ((LiteralExpr)((CompareExpr)Filter(filter)).Right).Value!.Value.Kind;

        KindOf("5").Should().Be(ValueKind.Int32);            // narrowed to the column's kind
        KindOf("99999999999").Should().Be(ValueKind.Int64);  // too big for Edm.Int32: widened, not truncated
        KindOf("9223372036854775808").Should().Be(ValueKind.Decimal);
        RightOf("Total gt 1.5").Should().Be(ValueKind.Decimal);
        RightOf("Ratio gt 1.5e3").Should().Be(ValueKind.Double);
        RightOf("Score gt 1.5").Should().Be(ValueKind.Single);
        RightOf("Name eq 'it''s'").Should().Be(ValueKind.String);
        RightOf("Uid eq 01234567-89ab-cdef-0123-456789abcdef").Should().Be(ValueKind.Guid);
        RightOf("Created gt 2025-12-01T10:00:00Z").Should().Be(ValueKind.DateTimeOffset);
        RightOf("Stamp gt 2025-12-01T10:00:00+02:00").Should().Be(ValueKind.DateTime);
        RightOf("Day eq 2025-12-01").Should().Be(ValueKind.DateOnly);
        RightOf("At lt 13:20:00.5").Should().Be(ValueKind.TimeOnly);
        RightOf("Active eq true").Should().Be(ValueKind.Boolean);
        RightOf("Small eq 7").Should().Be(ValueKind.Byte);
        RightOf("Big eq 7").Should().Be(ValueKind.Int64);
    }

    [Fact]
    public void A_DateTimeOffset_literal_for_a_DateTime_member_becomes_UTC()
    {
        var v = ((LiteralExpr)((CompareExpr)Filter("Stamp gt 2025-12-01T10:00:00+02:00")).Right).Value!.Value;
        v.DateTime.Should().Be(new DateTime(2025, 12, 1, 8, 0, 0));
    }

    [Fact]
    public void Enum_literals_resolve_to_the_member_value_in_the_underlying_kind()
    {
        var plain = (LiteralExpr)((CompareExpr)Filter("Status eq 'Shipped'")).Right;
        plain.Value!.Value.Should().Be(SqlValue.Of(2));
        plain.EnumType!.FullName.Should().Be("Test.TStatus");
        ((LiteralExpr)((CompareExpr)Filter("Status eq Test.TStatus'Paid'")).Right).Value!.Value.I64.Should().Be(1);
        ((LiteralExpr)((CompareExpr)Filter("Status eq '3'")).Right).Value!.Value.I64.Should().Be(3);
        var flags = (LiteralExpr)((CompareExpr)Filter("Flags eq 'Gift,Fragile'")).Right;
        flags.Value!.Value.Should().Be(SqlValue.Of((short)5));
        Error("$filter=Status eq 'Bogus'").Message.Should().Contain("'Bogus' is not a member of Test.TStatus");
        Error("$filter=Status eq Test.TTags'Gift'").Code.Should().Be("TypeError");
        Error("$filter=Status eq 2").Code.Should().Be("TypeError");
    }

    [Fact]
    public void Arithmetic_follows_OData_precedence()
    {
        // add < mul: Id add (2 mul 3); comparison binds loosest.
        var c = (CompareExpr)Filter("Id add 2 mul 3 eq 11");
        var add = (ArithExpr)c.Left;
        add.Op.Should().Be(ArithOp.Add);
        ((ArithExpr)add.Right!).Op.Should().Be(ArithOp.Mul);

        // Left-associative: Id sub 1 sub 2 is (Id sub 1) sub 2.
        var sub = (ArithExpr)((CompareExpr)Filter("Id sub 1 sub 2 eq 0")).Left;
        ((ArithExpr)sub.Left).Op.Should().Be(ArithOp.Sub);

        // Unary minus, mod and div; kinds are promoted (Int32 with Decimal is Decimal).
        ((ArithExpr)((CompareExpr)Filter("-Total lt 0")).Left).Op.Should().Be(ArithOp.Negate);
        ((ArithExpr)((CompareExpr)Filter("Id mod 2 eq 0")).Left).Op.Should().Be(ArithOp.Mod);
        ((CompareExpr)Filter("Id mul 1.5 gt 2")).Left.Type.Kind.Should().Be(ValueKind.Decimal);
        ((CompareExpr)Filter("Total add Ratio gt 2")).Left.Type.Kind.Should().Be(ValueKind.Double);
    }

    [Fact]
    public void And_binds_tighter_than_or_and_not_negates_a_comparison()
    {
        var or = (LogicalExpr)Filter("Id eq 1 or Id eq 2 and Id eq 3");
        or.IsOr.Should().BeTrue();
        ((LogicalExpr)or.Right).IsOr.Should().BeFalse();
        Filter("not Total gt 5").Should().BeOfType<NotExpr>().Which.Inner.Should().BeOfType<CompareExpr>();
    }

    [Theory]
    [InlineData("length(Name) eq 3", ScalarFunction.Length, ValueKind.Int32)]
    [InlineData("indexof(Name,'a') eq 0", ScalarFunction.IndexOf, ValueKind.Int32)]
    [InlineData("substring(Name,1) eq 'a'", ScalarFunction.Substring, ValueKind.String)]
    [InlineData("substring(Name,1,2) eq 'a'", ScalarFunction.Substring, ValueKind.String)]
    [InlineData("trim(Name) eq 'a'", ScalarFunction.Trim, ValueKind.String)]
    [InlineData("concat(Name,'a') eq 'a'", ScalarFunction.Concat, ValueKind.String)]
    [InlineData("tolower(Name) eq 'a'", ScalarFunction.ToLower, ValueKind.String)]
    [InlineData("year(Created) eq 2026", ScalarFunction.Year, ValueKind.Int32)]
    [InlineData("month(Day) eq 1", ScalarFunction.Month, ValueKind.Int32)]
    [InlineData("day(Stamp) eq 1", ScalarFunction.Day, ValueKind.Int32)]
    [InlineData("hour(At) eq 1", ScalarFunction.Hour, ValueKind.Int32)]
    [InlineData("minute(Created) eq 1", ScalarFunction.Minute, ValueKind.Int32)]
    [InlineData("second(At) eq 1", ScalarFunction.Second, ValueKind.Int32)]
    [InlineData("date(Created) eq 2026-01-01", ScalarFunction.Date, ValueKind.DateOnly)]
    [InlineData("time(Stamp) eq 10:00:00", ScalarFunction.Time, ValueKind.TimeOnly)]
    [InlineData("round(Total) eq 1", ScalarFunction.Round, ValueKind.Decimal)]
    [InlineData("floor(Ratio) eq 1", ScalarFunction.Floor, ValueKind.Double)]
    [InlineData("ceiling(Score) eq 1", ScalarFunction.Ceiling, ValueKind.Single)]
    public void Canonical_functions_have_their_result_kind(string filter, ScalarFunction function, ValueKind kind)
    {
        var f = (FuncExpr)((CompareExpr)Filter(filter)).Left;
        f.Function.Should().Be(function);
        f.Type.Kind.Should().Be(kind);
    }

    [Fact]
    public void Now_is_a_value_and_comparisons_of_two_columns_are_allowed()
    {
        ((CompareExpr)Filter("Created lt now()")).Right.Should().BeOfType<FuncExpr>().Which.Function.Should().Be(ScalarFunction.Now);
        Filter("Stamp lt Created").Should().BeOfType<CompareExpr>();
    }

    [Theory]
    [InlineData("$filter=length(Id) eq 1", "TypeError")]
    [InlineData("$filter=hour(Day) eq 1", "TypeError")]
    [InlineData("$filter=year(At) eq 1", "TypeError")]
    [InlineData("$filter=round(Name) eq 1", "TypeError")]
    [InlineData("$filter=substring(Name,'a') eq 'b'", "TypeError")]
    [InlineData("$filter=substring(Name,3000000000) eq 'b'", "InvalidLiteral")]
    [InlineData("$filter=length(Name,Name) eq 1", "SyntaxError")]
    [InlineData("$filter=Name add 1 eq 2", "TypeError")]
    [InlineData("$filter=Total div 0 gt 1", "InvalidLiteral")]
    [InlineData("$filter=Id mod 0 eq 1", "InvalidLiteral")]
    [InlineData("$filter=Total gt 'x'", "TypeError")]
    [InlineData("$filter=Uid eq '01234567-89ab-cdef-0123-456789abcdef'", "TypeError")]
    [InlineData("$filter=Created gt 2025-12-01", "TypeError")]
    [InlineData("$filter=Id has 'Gift'", "TypeError")]
    [InlineData("$filter=Name", "TypeError")]
    [InlineData("$filter=foo(Name) eq 1", "UnknownFunction")]
    [InlineData("$filter=Nope eq 1", "UnknownProperty")]
    public void Type_errors_are_400s(string query, string code)
    {
        var e = Error(query);
        e.Status.Should().Be(400);
        e.Code.Should().Be(code);
    }

    [Theory]
    [InlineData("$filter=Total divby 2 gt 1", "Operator 'divby'")]
    [InlineData("$filter=Ratio mod 2 eq 1", "'mod' on Edm.Double")]
    [InlineData("$filter=fractionalseconds(Created) eq 0", "Function 'fractionalseconds'")]
    [InlineData("$filter=geo.distance(Name,Name) lt 1", "Function 'geo.distance'")]
    [InlineData("$filter=Ratio eq INF", "The INF and NaN literals")]
    [InlineData("$filter=Created gt duration'P1D'", "The duration literal")]
    [InlineData("$filter=contains(Name,Name)", "contains with a non-literal second argument")]
    [InlineData("$filter=Customer/Name eq 'x'", "Paths through the single-valued navigation 'Customer' in a filter")]
    [InlineData("$filter=Lines/$count gt 1", "Lines/$count")]
    [InlineData("$filter=Test.TOrder/Id eq 1", "The qualified name 'Test.TOrder' (type casts)")]
    [InlineData("$filter=$it/Id eq 1", "$it")]
    [InlineData("$filter=Id in (1,Big)", "'in' with values other than literals")]
    [InlineData("$filter=(Id eq 1) eq true", "Comparing boolean expressions")]
    [InlineData("$search=x", "Query option '$search'")]
    [InlineData("$compute=Id as X", "Query option '$compute'")]
    [InlineData("$expand=*", "$expand=*")]
    [InlineData("$expand=Lines($levels=2)", "Query option '$levels'")]
    [InlineData("$expand=Lines/$ref", "$expand=Lines/$ref")]
    [InlineData("$expand=Lines($apply=aggregate($count as C))", "$apply inside $expand")]
    [InlineData("$apply=compute(Id as X)", "Transformation 'compute' (supported: filter, groupby, aggregate)")]
    [InlineData("$apply=groupby((Id))&$expand=Lines", "$expand together with $apply")]
    [InlineData("$select=Name/Length", "Paths in $select")]
    [InlineData("$select=Customer", "Selecting navigation 'Customer' without expanding it")]
    [InlineData("$orderby=length(Name)", "Expressions other than a property in $orderby")]
    [InlineData("$format=xml", "$format=xml")]
    public void Unsupported_features_are_400s_that_name_the_feature(string query, string feature)
    {
        var e = Error(query);
        e.Status.Should().Be(400);
        e.Code.Should().Be("NotSupported");
        e.Message.Should().Be($"{feature} is not supported by this service.");
    }

    [Fact]
    public void Parameter_aliases_substitute_expressions_and_a_missing_alias_is_null()
    {
        var c = (CompareExpr)Plan("$filter=Total gt @min&@min=10").Filter!;
        ((LiteralExpr)c.Right).Value!.Value.Should().Be(SqlValue.Of(10m));
        ((CompareExpr)Plan("$filter=Total gt @missing").Filter!).Right.Should().BeOfType<LiteralExpr>().Which.IsNull.Should().BeTrue();
        Plan("$filter=@cond&@cond=Total gt 1").Filter.Should().BeOfType<CompareExpr>();
        Plan("$filter=Status eq @s&@s='Paid'").Filter.Should().BeOfType<CompareExpr>();
        Plan("$expand=Lines($filter=Qty gt @q)&@q=5").Expand[0].Filter.Should().BeOfType<CompareExpr>();
        Error("$filter=Id eq @a&@a=@b&@b=1").Message.Should().Contain("can't refer to another alias");
        Error("$filter=Id eq @a&@a=1&@a=2").Code.Should().Be("DuplicateQueryOption");
        Error("$filter=Id eq 1&@1x=2").Code.Should().Be("SyntaxError");
        Error("$filter=Id eq @a&@a=1 eq").Target.Should().Be("@a");
    }

    [Fact]
    public void Option_names_are_case_insensitive_the_dollar_is_optional_and_custom_options_are_ignored()
    {
        Plan("$FILTER=Id eq 1").Filter.Should().NotBeNull();
        Plan("top=3").Top.Should().Be(3);
        Plan("foo=bar").Filter.Should().BeNull();
        Error("$top=1&top=2").Code.Should().Be("DuplicateQueryOption");
        Error("$foo=1").Code.Should().Be("UnknownQueryOption");
    }

    [Fact]
    public void Select_keeps_declaration_order_and_star_selects_every_member()
    {
        Plan("$select=Total,Id").Select.Select(m => m.Name).Should().Equal("Id", "Total");
        Plan("$select=*").Select.Should().HaveCount(ODataEntityType.Of<TOrder>().Members.Length);
        Error("$select=Lines").Code.Should().Be("NotSupported");   // a navigation needs $expand
        Plan("$select=Id,Lines&$expand=Lines").Select.Should().ContainSingle();
    }

    [Fact]
    public void Expand_parses_nested_options_single_valued_navigations_and_depth()
    {
        var plan = Plan("$expand=Lines($filter=Qty gt 1;$orderby=Qty desc;$top=2;$skip=1;$count=true;$select=Id;$expand=Product($select=Name)),Customer");
        plan.Expand.Should().HaveCount(2);
        var lines = plan.Expand[0];
        (lines.Top, lines.Skip, lines.Count).Should().Be((2, 1, true));
        lines.OrderBy.Should().ContainSingle().Which.Descending.Should().BeTrue();
        lines.Expand.Should().ContainSingle().Which.Navigation.Name.Should().Be("Product");
        plan.Expand[1].Navigation.IsCollection.Should().BeFalse();
        Error("$expand=Customer($filter=Id eq 1)").Message.Should().Be("$filter does not apply to the single-valued navigation 'Customer'.");
        Error("$expand=Customer($expand=Orders($expand=Lines))").Code.Should().Be("LimitExceeded");
        Error("$expand=Lines,Lines").Code.Should().Be("DuplicateExpand");
        Error("$expand=Name").Code.Should().Be("InvalidExpand");
        Error("$expand=Nope").Code.Should().Be("UnknownNavigation");
    }

    [Fact]
    public void Apply_validates_aggregates_by_kind()
    {
        var plan = Plan("$apply=filter(Total gt 1)/groupby((Status,Active),aggregate(Total with sum as S,Small with average as A,Day with min as D,$count as C))");
        plan.Apply!.Output.Members.Select(m => (m.Name, m.Kind)).Should().Equal(
            ("Status", ValueKind.Int32), ("Active", ValueKind.Boolean), ("S", ValueKind.Decimal), ("A", ValueKind.Double), ("D", ValueKind.DateOnly), ("C", ValueKind.Int64));
        Error("$apply=aggregate(Name with sum as S)").Code.Should().Be("TypeError");
        Error("$apply=aggregate(Status with sum as S)").Code.Should().Be("TypeError");
        Error("$apply=aggregate(Uid with max as S)").Code.Should().Be("TypeError");
        Error("$apply=aggregate(Total with sum as S,Total with max as S)").Code.Should().Be("InvalidApply");
        Error("$apply=groupby((Id),aggregate($count as Id))").Code.Should().Be("InvalidApply");
    }

    [Fact]
    public void Keys_parse_by_the_key_kind()
    {
        Composer.Query<TOrder>("", ODataRequestKind.Entity, "5").Plan.Key.Should().Be(SqlValue.Of(5));
        Composer.Query<TOrder>("", ODataRequestKind.Entity, "Id=5").Plan.Key.Should().Be(SqlValue.Of(5));
        Composer.Query<TProduct>("", ODataRequestKind.Entity, "9000000001").Plan.Key.Should().Be(SqlValue.Of(9000000001L));
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("", ODataRequestKind.Entity, "99999999999")).Code.Should().Be("InvalidKey");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("", ODataRequestKind.Entity, "'a'")).Code.Should().Be("InvalidKey");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$filter=Id eq 1", ODataRequestKind.Entity, "1")).Code.Should().Be("InvalidQueryOption");
        Assert.Throws<ODataException>(() => Composer.Query<TOrder>("$top=1", ODataRequestKind.Count)).Code.Should().Be("InvalidQueryOption");
    }
}
