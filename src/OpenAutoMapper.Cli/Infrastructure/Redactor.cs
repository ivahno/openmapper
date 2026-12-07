using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Cli.Infrastructure;

/// <summary>
/// Removes connection strings and passwords from everything the tool writes: its own messages, the argument
/// parser's errors (which echo tokens) and exception messages. Secrets are registered as soon as they are seen,
/// starting with the raw arguments before parsing.
/// </summary>
internal sealed partial class Redactor
{
    private const string Mask = "***";
    private readonly object _gate = new();
    private readonly List<string> _secrets = [];

    /// <summary>Registers anything in the arguments that looks like a connection string or a password.</summary>
    public void AddArguments(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if ((arg is "--connection" or "-c") && i + 1 < args.Count)
            {
                AddConnectionString(args[i + 1]);
            }
            else if (arg.StartsWith("--connection=", StringComparison.Ordinal) || arg.StartsWith("--connection:", StringComparison.Ordinal))
            {
                AddConnectionString(arg.Substring("--connection=".Length));
            }
            else if (arg.StartsWith("-c=", StringComparison.Ordinal) || arg.StartsWith("-c:", StringComparison.Ordinal))
            {
                AddConnectionString(arg.Substring(3));
            }
            else if (PasswordPattern().IsMatch(arg) || UriPasswordPattern().IsMatch(arg))
            {
                AddConnectionString(arg);
            }
        }
    }

    /// <summary>Registers a connection string and the password inside it.</summary>
    public void AddConnectionString(string? connectionString)
    {
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        Add(connectionString);
        try
        {
            var parsed = new SqlConnectionStringBuilder(connectionString);
            if (!string.IsNullOrEmpty(parsed.Password))
            {
                Add(parsed.Password);
                // Also register the escaped double-quote representation in case it appears raw in output.
                Add(parsed.Password.Replace("\"", "\"\"", StringComparison.Ordinal));
            }
        }
        catch (ArgumentException)
        {
            // Not a SQL Server connection string (or malformed): Npgsql's parser below, then the regex fallback.
        }

        try
        {
            var npgsql = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
            if (!string.IsNullOrEmpty(npgsql.Password))
            {
                Add(npgsql.Password);
                Add(npgsql.Password.Replace("\"", "\"\"", StringComparison.Ordinal));
                Add(npgsql.Password.Replace("'", "''", StringComparison.Ordinal));
            }
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException)
        {
            // Not a PostgreSQL connection string: the URI and regex fallbacks below still mask embedded passwords.
        }

        if (Uri.TryCreate(connectionString, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, "postgres", StringComparison.OrdinalIgnoreCase) || string.Equals(uri.Scheme, "postgresql", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrEmpty(uri.UserInfo))
        {
            var colon = uri.UserInfo.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0 && colon + 1 < uri.UserInfo.Length)
            {
                var rawPassword = uri.UserInfo.Substring(colon + 1);
                Add(rawPassword);
                try
                {
                    Add(Uri.UnescapeDataString(rawPassword));
                }
                catch (UriFormatException)
                {
                }
            }
        }

        foreach (Match match in PasswordPattern().Matches(connectionString))
        {
            Add(match.Groups["value"].Value.Trim().Trim('"', '\''));
        }
    }

    public string Redact(string text)
    {
        string[] snapshot;
        lock (_gate)
        {
            snapshot = _secrets.ToArray();
        }

        foreach (var secret in snapshot)
        {
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }

        text = PasswordPattern().Replace(text, m => m.Groups["key"].Value + "=" + Mask);
        return UriPasswordPattern().Replace(text, m => m.Groups["prefix"].Value + Mask + "@");
    }

    private void Add(string secret)
    {
        if (secret.Length < 3)
        {
            return;
        }

        lock (_gate)
        {
            if (!_secrets.Contains(secret))
            {
                _secrets.Add(secret);
                _secrets.Sort((a, b) => b.Length.CompareTo(a.Length)); // longest first: a password inside a connection string
            }
        }
    }

    [GeneratedRegex("(?<key>password|pwd)\\s*=\\s*(?<value>\"(?:[^\"]|\"\")*\"|'(?:[^']|'')*'|[^;]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordPattern();

    [GeneratedRegex("(?<prefix>(?:postgres|postgresql)://[^/\\s:@]+:)(?<value>[^@\\s/]+)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UriPasswordPattern();
}

/// <summary>A writer that redacts whole lines before they reach the console (a secret can't be split across writes).</summary>
internal sealed class RedactingWriter(TextWriter inner, Redactor redactor) : TextWriter
{
    private readonly StringBuilder _line = new();

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        _line.Append(value);
        if (value == '\n')
        {
            FlushLine();
        }
    }

    public override void Write(string? value)
    {
        foreach (var c in value ?? "")
        {
            Write(c);
        }
    }

    public override void Flush()
    {
        FlushLine();
        inner.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Flush();
        }

        base.Dispose(disposing);
    }

    private void FlushLine()
    {
        if (_line.Length > 0)
        {
            inner.Write(redactor.Redact(_line.ToString()));
            _line.Clear();
        }
    }
}
