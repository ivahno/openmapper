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
/// Checks against a database the queries an assembly's generated code registered (result columns by name, their
/// types and nullability, the parameter types the database infers) and the [SqlColumn] metadata the code was built
/// with (the source of every parameter type and OUTPUT table variable, which describing a query can't see).
/// One check per query or table, so a test framework can show one test each:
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

    /// <summary>Checks every table of <paramref name="assembly"/>'s metadata, then every query it registered.</summary>
    public async Task<IReadOnlyList<CheckReport>> VerifyAsync(Assembly assembly, CancellationToken cancellationToken = default)
    {
        var reports = new List<CheckReport>();
        foreach (var table in MetadataRegistry.Read(assembly))
        {
            reports.Add(await VerifyAsync(table, cancellationToken).ConfigureAwait(false));
        }

        foreach (var query in QueryRegistry.Read(assembly))
        {
            reports.Add(await VerifyAsync(query, cancellationToken).ConfigureAwait(false));
        }

        return reports;
    }

    /// <summary>Checks one table or view of the [SqlColumn] metadata against the database.</summary>
    public async Task<TableReport> VerifyAsync(TableMetadata table, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(table);
        var findings = new List<QueryFinding>();
        IReadOnlyList<DescribedColumn>? actual;
        try
        {
            actual = await _describer.DescribeTableAsync(table.Schema, table.Table, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlDescribeException exception) when (exception.Failure == DescribeFailure.PermissionDenied)
        {
            findings.Add(Info($"The login may not read it: {exception.Message}"));
            return new TableReport(table, QueryOutcome.Inconclusive, findings);
        }

        if (actual is null)
        {
            findings.Add(Error($"The database has no table or view {table.Name}."));
            return new TableReport(table, QueryOutcome.Failed, findings);
        }

        foreach (var column in table.Columns)
        {
            var match = actual.FirstOrDefault(c => string.Equals(c.Name, column.Column, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                findings.Add(Error($"Column '{column.Column}' is not in the database."));
                continue;
            }

            if (!_describer.SameType(column.StoreType, match.StoreType))
            {
                findings.Add(Error($"Column '{column.Column}' is {match.StoreType} in the database but {column.StoreType} in the metadata; parameters compared with it and OUTPUT through it use the metadata's type. Regenerate the metadata."));
            }

            if (match.IsNullable && !column.IsNullable)
            {
                findings.Add(Error($"Column '{column.Column}' can be NULL in the database but not in the metadata; a NULL would fail where the code reads it as not null. Regenerate the metadata."));
            }
            else if (!match.IsNullable && column.IsNullable)
            {
                findings.Add(Warning($"Column '{column.Column}' is NOT NULL in the database but nullable in the metadata."));
            }
        }

        foreach (var extra in actual.Where(c => !table.Columns.Any(m => string.Equals(m.Column, c.Name, StringComparison.OrdinalIgnoreCase))))
        {
            findings.Add(Info($"The database has column '{extra.Name}' ({extra.StoreType}), which the metadata doesn't list."));
        }

        var outcome = findings.Any(f => f.Severity == FindingSeverity.Error) ? QueryOutcome.Failed : QueryOutcome.Passed;
        return new TableReport(table, outcome, findings);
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
        catch (SqlDescribeException exception) when (exception.Failure == DescribeFailure.PermissionDenied)
        {
            findings.Add(Info($"The login lacks a permission the statement needs (describing it needs the same permissions as running it): {exception.Message}"));
            return new QueryReport(query, QueryOutcome.Inconclusive, "not checked", findings);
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

        var isPostgres = string.Equals(query.Provider, "postgres", StringComparison.OrdinalIgnoreCase);
        if (query.Returns == "scalar")
        {
            // Read by position; a NULL in a non-nullable value-type scalar gives default (documented), so no nullability check.
            if (query.Columns.Count > 0)
            {
                CheckType(query.Columns[0], columns[0], "The first column", exactTypes, isPostgres, findings);
            }

            return;
        }

        var used = new HashSet<DescribedColumn>();
        foreach (var expected in query.Columns)
        {
            // A list of scalars from a procedure has no column name: it reads the first column.
            var actual = expected.Name.Length == 0
                ? columns[0]
                : Find(columns, expected.Name);
            if (actual is null)
            {
                findings.Add(Error($"Column '{expected.Name}' is not in the result; the database returns {Names(columns)}."));
                continue;
            }

            used.Add(actual);
            var label = expected.Name.Length == 0 ? "The first column" : $"Column '{expected.Name}'";
            CheckType(expected, actual, label, exactTypes, isPostgres, findings);
            if (actual.IsNullable && actual.NullabilityKnown && !expected.AcceptsNull)
            {
                // The build knew it was NOT NULL: the database changed. Otherwise (expressions, CAST, procedures)
                // SQL Server's answer can be conservative.
                findings.Add(expected.BuildNullable == false
                    ? Error($"{label} can be NULL in the database, but the member it is read into can't hold NULL.")
                    : Warning($"{label} may be NULL according to the database (it can be conservative for expressions), but the member it is read into can't hold NULL; a NULL would fail at runtime."));
            }
        }

        foreach (var extra in columns.Where(c => !used.Contains(c)))
        {
            findings.Add(Warning($"The result also has column '{extra.Name}' ({extra.StoreType}), which nothing reads."));
        }
    }

    private void CheckType(RegisteredColumn expected, DescribedColumn actual, string what, bool exactTypes, bool isPostgres, List<QueryFinding> findings)
    {
        var fits = _describer.Fits(actual.StoreType, expected.Kind);
        if (exactTypes && expected.StoreType.Length > 0 && !_describer.SameType(expected.StoreType, actual.StoreType))
        {
            var action = isPostgres ? "run oam sql prepare" : "regenerate the table metadata";
            findings.Add(Error($"{what} is {actual.StoreType} in the database but was {expected.StoreType} when the code was built{(fits ? "" : $", and it can't be read into {expected.Kind}")}; {action}."));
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
                findings.Add(parameter.IsExplicit
                    ? Warning($"Parameter '{parameter.Name}' is sent as {parameter.StoreType} as its [SqlParam] says, but the database would infer {actual.StoreType}; one is converted to the other.")
                    : Error($"Parameter '{parameter.Name}' is sent as {parameter.StoreType}, but the database expects {actual.StoreType}: one is converted to the other (a key is scanned instead of sought, or characters are lost). Regenerate the table metadata, or set the type with [SqlParam]."));
            }
        }
    }

    // As the reader resolves it when it runs: the column of that name (ignoring case), else the single column that
    // matches ignoring underscores (SqlShape.NamesMatch: a member ItemId of a query without a description meets item_id).
    private static DescribedColumn? Find(IReadOnlyList<DescribedColumn> columns, string name)
    {
        var exact = columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var matching = columns.Where(c => SqlShape.NamesMatch(c.Name, name)).Take(2).ToList();
        return matching.Count == 1 ? matching[0] : null;
    }

    private static string Names(IEnumerable<DescribedColumn> columns) => string.Join(", ", columns.Select(c => c.Name.Length == 0 ? "(no name)" : c.Name));

    private static QueryFinding Error(string message) => new(FindingSeverity.Error, message);

    private static QueryFinding Warning(string message) => new(FindingSeverity.Warning, message);

    private static QueryFinding Info(string message) => new(FindingSeverity.Info, message);
}
