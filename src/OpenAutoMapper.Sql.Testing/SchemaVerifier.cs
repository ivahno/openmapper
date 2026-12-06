#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenAutoMapper.Sql.Schema;

namespace OpenAutoMapper.Sql.Testing;

public sealed class SchemaVerifierOptions
{
    /// <summary>
    /// Run a query the database can't describe, to learn its shape (NULL parameters, rolled back), when the
    /// database carries the fixture marker. Default true; never happens on an unmarked database.
    /// </summary>
    public bool RunUndescribableOnFixture { get; set; } = true;
}

/// <summary>
/// Checks the queries an assembly's generated code registered against a database: result columns by name,
/// their types and nullability, and the parameter types the database infers. One check per query, so a test
/// framework can show one test per query:
/// <code>
/// public static IEnumerable&lt;object[]&gt; Queries =&gt; QueryRegistry.Names(typeof(ItemQueries).Assembly).Select(n =&gt; new object[] { n });
///
/// [Theory, MemberData(nameof(Queries))]
/// public async Task Query_matches_the_database(string name)
/// {
///     await using var connection = await OpenAsync();
///     var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));
///     (await verifier.VerifyAsync(QueryRegistry.Get(typeof(ItemQueries).Assembly, name))).ThrowIfFailed();
/// }
/// </code>
/// </summary>
public sealed class SchemaVerifier
{
    private readonly ISqlSchemaDescriber _describer;
    private readonly SchemaVerifierOptions _options;

    public SchemaVerifier(ISqlSchemaDescriber describer, SchemaVerifierOptions? options = null)
    {
        _describer = describer ?? throw new ArgumentNullException(nameof(describer));
        _options = options ?? new SchemaVerifierOptions();
    }

    /// <summary>Checks every query registered in <paramref name="assembly"/>.</summary>
    public async Task<IReadOnlyList<QueryReport>> VerifyAsync(Assembly assembly, CancellationToken cancellationToken = default)
    {
        var reports = new List<QueryReport>();
        foreach (var query in QueryRegistry.Read(assembly))
        {
            reports.Add(await VerifyAsync(query, cancellationToken).ConfigureAwait(false));
        }

        return reports;
    }

    public async Task<QueryReport> VerifyAsync(RegisteredQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var findings = new List<QueryFinding>();
        QueryDescription? description = null;
        IReadOnlyList<DescribedColumn> columns;
        string checkedBy;
        try
        {
            description = await _describer.DescribeAsync(query, cancellationToken).ConfigureAwait(false);
            columns = description.Columns;
            checkedBy = "described";
        }
        catch (SqlDescribeException exception) when (exception.Failure == DescribeFailure.CompileError)
        {
            findings.Add(Error($"The SQL no longer compiles against the database: {exception.Message}"));
            return new QueryReport(query, QueryOutcome.Failed, "described", findings);
        }
        catch (SqlDescribeException exception)
        {
            if (!_options.RunUndescribableOnFixture)
            {
                findings.Add(Info($"The database can't describe it without running it, and running is disabled: {exception.Message}"));
                return new QueryReport(query, QueryOutcome.Inconclusive, "not checked", findings);
            }

            if (!await _describer.IsFixtureAsync(cancellationToken).ConfigureAwait(false))
            {
                findings.Add(Info($"The database can't describe it without running it ({exception.Message}), and it is not a fixture database, so it was not run. Check it against a database carrying the fixture marker."));
                return new QueryReport(query, QueryOutcome.Inconclusive, "not checked", findings);
            }

            try
            {
                columns = await _describer.ExecuteForShapeAsync(query, cancellationToken).ConfigureAwait(false);
                checkedBy = "run on a fixture (rolled back)";
            }
            catch (Exception run) when (run is not OperationCanceledException)
            {
                findings.Add(Info($"The database can't describe it ({exception.Message}), and running it with NULL parameters failed: {run.Message}"));
                return new QueryReport(query, QueryOutcome.Inconclusive, "not checked", findings);
            }
        }

        CompareColumns(query, columns, exactTypes: description is not null, findings);
        if (description?.Parameters is { } inferred)
        {
            CompareParameters(query, inferred, findings);
        }

        if (description?.ParameterNote is { } note)
        {
            findings.Add(Info("Some parameter types were not checked: " + note));
        }

        var outcome = findings.Any(f => f.Severity == FindingSeverity.Error) ? QueryOutcome.Failed : QueryOutcome.Passed;
        return new QueryReport(query, outcome, checkedBy, findings);
    }

    private void CompareColumns(RegisteredQuery query, IReadOnlyList<DescribedColumn> columns, bool exactTypes, List<QueryFinding> findings)
    {
        if (query.Returns is "rowcount" or "none")
        {
            if (columns.Count > 0)
            {
                findings.Add(Warning($"It returns a result set ({Names(columns)}) that the method ignores."));
            }

            return;
        }

        if (columns.Count == 0)
        {
            findings.Add(Error("It returns no result set, but the method reads one."));
            return;
        }

        if (query.Returns == "scalar")
        {
            // Read by position; a NULL in a non-nullable value-type scalar gives default (documented), so no nullability check.
            if (query.Columns.Count > 0)
            {
                CheckType(query.Columns[0], columns[0], "The first column", exactTypes, findings);
            }

            return;
        }

        var used = new HashSet<DescribedColumn>();
        foreach (var expected in query.Columns)
        {
            var actual = columns.FirstOrDefault(c => string.Equals(c.Name, expected.Name, StringComparison.OrdinalIgnoreCase));
            if (actual is null)
            {
                findings.Add(Error($"Column '{expected.Name}' is not in the result; the database returns {Names(columns)}."));
                continue;
            }

            used.Add(actual);
            CheckType(expected, actual, $"Column '{expected.Name}'", exactTypes, findings);
            if (actual.IsNullable && !expected.AcceptsNull)
            {
                findings.Add(expected.StoreType.Length > 0
                    ? Error($"Column '{expected.Name}' can be NULL in the database, but the member it is read into can't hold NULL.")
                    : Warning($"Column '{expected.Name}' may be NULL according to the database (it can be conservative for expressions), but the member it is read into can't hold NULL; a NULL would fail at runtime."));
            }
        }

        foreach (var extra in columns.Where(c => !used.Contains(c)))
        {
            findings.Add(Warning($"The result also has column '{extra.Name}' ({extra.StoreType}), which nothing reads."));
        }
    }

    private void CheckType(RegisteredColumn expected, DescribedColumn actual, string what, bool exactTypes, List<QueryFinding> findings)
    {
        var fits = _describer.Fits(actual.StoreType, expected.Kind);
        if (exactTypes && expected.StoreType.Length > 0 && !_describer.SameType(expected.StoreType, actual.StoreType))
        {
            findings.Add(Error($"{what} is {actual.StoreType} in the database but was {expected.StoreType} when the code was built{(fits ? "" : $", and it can't be read into {expected.Kind}")}; regenerate the table metadata."));
        }
        else if (!fits)
        {
            findings.Add(Error($"{what} is {actual.StoreType} in the database and can't be read into {expected.Kind}."));
        }
    }

    private void CompareParameters(RegisteredQuery query, IReadOnlyList<DescribedParameter> inferred, List<QueryFinding> findings)
    {
        foreach (var parameter in query.Parameters.Where(p => !p.IsTable))
        {
            var actual = inferred.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (actual is not null && actual.StoreType.Length > 0 && !_describer.ParameterTypesAgree(parameter.StoreType, actual.StoreType))
            {
                findings.Add(Error($"Parameter '{parameter.Name}' is sent as {parameter.StoreType}, but the database expects {actual.StoreType}: one is converted to the other (a key is scanned instead of sought, or characters are lost). Regenerate the table metadata, or set the type with [SqlParam]."));
            }
        }
    }

    private static string Names(IEnumerable<DescribedColumn> columns) => string.Join(", ", columns.Select(c => c.Name.Length == 0 ? "(no name)" : c.Name));

    private static QueryFinding Error(string message) => new(FindingSeverity.Error, message);

    private static QueryFinding Warning(string message) => new(FindingSeverity.Warning, message);

    private static QueryFinding Info(string message) => new(FindingSeverity.Info, message);
}
