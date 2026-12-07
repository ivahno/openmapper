#nullable enable

using System;
using System.Collections.Generic;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// A lexical scan of PostgreSQL text: no parsing, only what the generator and the describer need. It skips string
/// literals ('…', E'…' with backslash escapes, $tag$…$tag$), quoted identifiers and comments (-- and nested /* */),
/// finds parameter placeholders exactly as Npgsql does (@name and :name, not after another @ or :), splits statements
/// at top-level semicolons, and records each statement's top-level keywords. Shared (linked source) by the generator
/// and the runtime describer, so both read SQL the same way (ADR 0003).
/// </summary>
internal static class PgSqlText
{
    /// <summary>A placeholder: its name and the character that introduced it ('@' or ':').</summary>
    public readonly struct Placeholder
    {
        public Placeholder(char prefix, string name)
        {
            Prefix = prefix;
            Name = name;
        }

        public char Prefix { get; }

        public string Name { get; }
    }

    /// <summary>One statement: its placeholders and its keywords outside parentheses, lower case, in order.</summary>
    public sealed class Statement
    {
        public List<Placeholder> Placeholders { get; } = new();

        public List<string> TopLevelWords { get; } = new();

        /// <summary>
        /// Whether a column taken straight from a NOT NULL table column can still be NULL: an outer join (LEFT, RIGHT or
        /// FULL JOIN) or ROLLUP, CUBE or GROUPING SETS anywhere in the statement, subqueries and CTEs included.
        /// </summary>
        public bool MayNullTableColumns { get; internal set; }

        /// <summary>Whether the statement has any text besides comments and whitespace.</summary>
        public bool IsEmpty => TopLevelWords.Count == 0 && Placeholders.Count == 0 && !_hasOther;

        internal bool _hasOther;

        /// <summary>
        /// Whether the statement returns rows: SELECT, VALUES, TABLE, SHOW, EXPLAIN, FETCH; INSERT, UPDATE, DELETE or
        /// MERGE with RETURNING; after a WITH list, whatever its main statement returns. Null when it can't tell.
        /// </summary>
        public bool? ReturnsRows
        {
            get
            {
                var words = TopLevelWords;
                if (words.Count == 0)
                {
                    return null;
                }

                var main = words[0];
                var index = 0;
                if (main == "with")
                {
                    // CTE bodies are parenthesized, so the first top-level statement keyword is the main statement's.
                    index = words.FindIndex(1, w => w is "select" or "values" or "table" or "insert" or "update" or "delete" or "merge");
                    if (index < 0)
                    {
                        return null;
                    }

                    main = words[index];
                }

                return main switch
                {
                    "select" or "values" or "table" or "show" or "explain" or "fetch" => true,
                    "insert" or "update" or "delete" or "merge" => words.IndexOf("returning", index) >= 0,
                    _ => main is "set" or "reset" or "lock" or "begin" or "commit" or "rollback" or "savepoint" or "release" or "create" or "alter" or "drop" or "truncate" or "grant" or "revoke" or "comment" or "call" or "do" or "listen" or "notify" or "unlisten" or "discard" or "analyze" or "vacuum" or "refresh"
                        ? false
                        : null,
                };
            }
        }
    }

    /// <summary>Scans <paramref name="sql"/> into statements (empty ones dropped).</summary>
    public static List<Statement> Scan(string sql)
    {
        var statements = new List<Statement>();
        var current = new Statement();
        var depth = 0;
        var i = 0;
        var n = sql.Length;
        var last = '\0';
        string? previousWord = null;

        while (i < n)
        {
            var ch = sql[i];

            // Comments.
            if (ch == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                while (i < n && sql[i] != '\n')
                {
                    i++;
                }

                last = ' ';
                continue;
            }

            if (ch == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                var level = 1;
                i += 2;
                while (i < n && level > 0)
                {
                    if (sql[i] == '/' && i + 1 < n && sql[i + 1] == '*')
                    {
                        level++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < n && sql[i + 1] == '/')
                    {
                        level--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }

                last = ' ';
                continue;
            }

            // Escaped string E'…' (backslash escapes; '' also closes and reopens).
            if ((ch == 'e' || ch == 'E') && !IsAsciiLetter(last) && i + 1 < n && sql[i + 1] == '\'')
            {
                i += 2;
                while (i < n)
                {
                    if (sql[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (sql[i] == '\'')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                current._hasOther = true;
                last = '\'';
                continue;
            }

            // Standard string or quoted identifier ('' and "" are two literals back to back, which is the same).
            if (ch == '\'' || ch == '"')
            {
                i++;
                while (i < n && sql[i] != ch)
                {
                    i++;
                }

                i++;
                current._hasOther = true;
                last = ch;
                continue;
            }

            // Dollar-quoted string: $$…$$ or $tag$…$tag$ (not $1, and not after an identifier character).
            if (ch == '$' && !IsIdentifierChar(last))
            {
                var tagEnd = i + 1;
                while (tagEnd < n && IsDollarTagChar(sql[tagEnd]) && !(tagEnd == i + 1 && char.IsDigit(sql[tagEnd])))
                {
                    tagEnd++;
                }

                if (tagEnd < n && sql[tagEnd] == '$')
                {
                    var tag = sql.Substring(i, tagEnd - i + 1);
                    var close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                    i = close < 0 ? n : close + tag.Length;
                    current._hasOther = true;
                    last = '$';
                    continue;
                }
            }

            // Placeholders, as Npgsql reads them: '@' or ':' not preceded by the same character, then name characters.
            if ((ch == '@' || ch == ':') && last != ch && i + 1 < n && IsParamNameChar(sql[i + 1]))
            {
                var start = i + 1;
                var end = start;
                while (end < n && IsParamNameChar(sql[end]))
                {
                    end++;
                }

                current.Placeholders.Add(new Placeholder(ch, sql.Substring(start, end - start)));
                last = sql[end - 1];
                i = end;
                continue;
            }

            if (ch == ';' && depth == 0)
            {
                if (!current.IsEmpty)
                {
                    statements.Add(current);
                }

                current = new Statement();
                previousWord = null;
                last = ch;
                i++;
                continue;
            }

            if (IsWordStart(ch) && !IsIdentifierChar(last))
            {
                var start = i;
                while (i < n && IsIdentifierChar(sql[i]))
                {
                    i++;
                }

                var word = sql.Substring(start, i - start).ToLowerInvariant();
                if (word == "join" && previousWord is "left" or "right" or "full" or "outer"
                    || word is "rollup" or "cube" || word == "sets" && previousWord == "grouping")
                {
                    current.MayNullTableColumns = true;
                }

                if (depth == 0)
                {
                    current.TopLevelWords.Add(word);
                }

                previousWord = word;
                last = sql[i - 1];
                continue;
            }

            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth = Math.Max(0, depth - 1);
            }

            if (!char.IsWhiteSpace(ch))
            {
                current._hasOther = true;
            }

            last = ch;
            i++;
        }

        if (!current.IsEmpty)
        {
            statements.Add(current);
        }

        return statements;
    }

    private static bool IsWordStart(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' || ch >= 128;

    private static bool IsIdentifierChar(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '$' || ch >= 128;

    private static bool IsDollarTagChar(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' || ch >= 128;

    // As Npgsql: E'…' starts an escaped string unless the E follows an ASCII letter.
    private static bool IsAsciiLetter(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    // As Npgsql: letters, digits, '_' and '.'.
    private static bool IsParamNameChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_' || ch == '.';
}
