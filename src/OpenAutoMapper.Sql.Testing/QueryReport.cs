#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenAutoMapper.Sql.Schema;

namespace OpenAutoMapper.Sql.Testing;

/// <summary>The result of checking one query.</summary>
public enum QueryOutcome
{
    /// <summary>The database agrees with what the build recorded (warnings may remain).</summary>
    Passed,

    /// <summary>The database disagrees: the generated code would fail or misbehave against it.</summary>
    Failed,

    /// <summary>The query could not be checked (not describable, and not run).</summary>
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

/// <summary>What the check found for one registered query.</summary>
public sealed class QueryReport
{
    public QueryReport(RegisteredQuery query, QueryOutcome outcome, string checkedBy, IReadOnlyList<QueryFinding> findings)
    {
        Query = query ?? throw new ArgumentNullException(nameof(query));
        Outcome = outcome;
        CheckedBy = checkedBy ?? throw new ArgumentNullException(nameof(checkedBy));
        Findings = findings ?? throw new ArgumentNullException(nameof(findings));
    }

    public RegisteredQuery Query { get; }

    public QueryOutcome Outcome { get; }

    /// <summary>How the shape was learned: "described", "run on a fixture (rolled back)" or "not checked".</summary>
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
        text.Append(Query.Name).Append(": ").Append(Outcome.ToString().ToLowerInvariant()).Append(" (").Append(CheckedBy).Append(')');
        foreach (var finding in Findings)
        {
            text.AppendLine().Append("  ").Append(finding);
        }

        return text.ToString();
    }
}

/// <summary>A registered query doesn't match the database (see <see cref="Report"/>).</summary>
public sealed class SchemaMismatchException : Exception
{
    public SchemaMismatchException(QueryReport report)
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

    public QueryReport? Report { get; }
}
