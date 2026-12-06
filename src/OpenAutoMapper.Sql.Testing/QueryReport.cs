#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenAutoMapper.Sql.Schema;

namespace OpenAutoMapper.Sql.Testing;

/// <summary>The result of checking one query or table.</summary>
public enum QueryOutcome
{
    /// <summary>The database agrees with what the build recorded (warnings may remain).</summary>
    Passed,

    /// <summary>The database disagrees: the generated code would fail or misbehave against it.</summary>
    Failed,

    /// <summary>It could not be checked (not describable and not run, or no permission).</summary>
    Inconclusive,
}

public enum FindingSeverity
{
    Error,
    Warning,
    Info,
}

public sealed record QueryFinding(FindingSeverity Severity, string Message)
{
    public override string ToString() => $"{Severity.ToString().ToLowerInvariant()}: {Message}";
}

/// <summary>What a check found for one query or one table.</summary>
public abstract class CheckReport
{
    protected CheckReport(string name, QueryOutcome outcome, string checkedBy, IReadOnlyList<QueryFinding> findings)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Outcome = outcome;
        CheckedBy = checkedBy ?? throw new ArgumentNullException(nameof(checkedBy));
        Findings = findings ?? throw new ArgumentNullException(nameof(findings));
    }

    /// <summary>The query ("Namespace.Type.Method") or table ("schema.table") checked.</summary>
    public string Name { get; }

    public QueryOutcome Outcome { get; }

    /// <summary>How it was checked: "described", "run on a fixture (rolled back)" or "not checked".</summary>
    public string CheckedBy { get; }

    public IReadOnlyList<QueryFinding> Findings { get; }

    public IEnumerable<QueryFinding> Errors => Findings.Where(f => f.Severity == FindingSeverity.Error);

    public IEnumerable<QueryFinding> Warnings => Findings.Where(f => f.Severity == FindingSeverity.Warning);

    /// <summary>Throws <see cref="SchemaMismatchException"/> when the check failed (or was inconclusive, unless allowed).</summary>
    public void ThrowIfFailed(bool allowInconclusive = false)
    {
        if (Outcome == QueryOutcome.Failed || (Outcome == QueryOutcome.Inconclusive && !allowInconclusive))
        {
            throw new SchemaMismatchException(this);
        }
    }

    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append(Name).Append(": ").Append(Outcome.ToString().ToLowerInvariant()).Append(" (").Append(CheckedBy).Append(')');
        foreach (var finding in Findings)
        {
            text.AppendLine().Append("  ").Append(finding);
        }

        return text.ToString();
    }
}

/// <summary>What the check found for one registered query.</summary>
public sealed class QueryReport : CheckReport
{
    public QueryReport(RegisteredQuery query, QueryOutcome outcome, string checkedBy, IReadOnlyList<QueryFinding> findings)
        : base(query?.Name!, outcome, checkedBy, findings)
    {
        Query = query!;
    }

    public RegisteredQuery Query { get; }
}

/// <summary>What the check found for one table or view of the [SqlColumn] metadata.</summary>
public sealed class TableReport : CheckReport
{
    public TableReport(TableMetadata table, QueryOutcome outcome, IReadOnlyList<QueryFinding> findings)
        : base(table?.Name!, outcome, "described", findings)
    {
        Table = table!;
    }

    public TableMetadata Table { get; }
}

/// <summary>A registered query or table doesn't match the database (see <see cref="Report"/>).</summary>
public sealed class SchemaMismatchException : Exception
{
    public SchemaMismatchException(CheckReport report)
        : base(report?.ToString())
    {
        Report = report ?? throw new ArgumentNullException(nameof(report));
    }

    public SchemaMismatchException()
    {
    }

    public SchemaMismatchException(string message)
        : base(message)
    {
    }

    public SchemaMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CheckReport? Report { get; }
}
