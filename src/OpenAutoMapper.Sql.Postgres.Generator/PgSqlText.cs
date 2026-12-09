#nullable enable

using System;
using System.Collections.Generic;
using System.Text;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// A lexical scan of PostgreSQL text that reads placeholders, literals, comments and statements exactly as Npgsql
/// does, since Npgsql decides which @name and :name it binds: a port of the state machine of Npgsql 10.0.3's
/// SqlQueryParser (PostgreSQL License, see THIRD-PARTY-NOTICES.md). Beyond Npgsql it records each statement's keywords
/// outside parentheses, and the places where Npgsql and PostgreSQL read the text differently, so a placeholder can't
/// hide from one of them. Shared (linked source) by the generator and the runtime describer.
/// </summary>
internal static class PgSqlText
{
    /// <summary>A placeholder: the character that introduced it ('@' or ':'), its name, and where it is in the SQL.</summary>
    public readonly struct Placeholder
    {
        public Placeholder(char prefix, string name, int start)
        {
            Prefix = prefix;
            Name = name;
            Start = start;
        }

        public char Prefix { get; }

        public string Name { get; }

        /// <summary>The index of the prefix character; the placeholder is <c>Name.Length + 1</c> characters long.</summary>
        public int Start { get; }
    }

    /// <summary>One statement: its placeholders and its keywords outside parentheses, lower case, in order.</summary>
    public sealed class Statement
    {
        public List<Placeholder> Placeholders { get; } = new();

        public List<string> TopLevelWords { get; } = new();

        /// <summary>For each of <see cref="TopLevelWords"/>, whether it follows a '.' (a qualified name such as <c>o.limit</c>, not a keyword).</summary>
        public List<bool> TopLevelWordQualified { get; } = new();

        /// <summary>Where the statement is in the SQL: from <see cref="Start"/> up to (not including) <see cref="End"/>, its ';'.</summary>
        public int Start { get; internal set; }

        public int End { get; internal set; }

        /// <summary>
        /// Whether a column taken straight from a NOT NULL table column can still be NULL: an outer join (LEFT, RIGHT or
        /// FULL JOIN) or ROLLUP, CUBE or GROUPING SETS anywhere in the statement, subqueries and CTEs included.
        /// </summary>
        public bool MayNullTableColumns { get; internal set; }

        /// <summary>Whether the statement contains an unquoted PostgreSQL positional placeholder ($1, $2, ...).</summary>
        public bool HasPositionalPlaceholder { get; internal set; }

        /// <summary>
        /// Whether a '*' outside parentheses is a select item (<c>*</c>, <c>t.*</c>): followed by ',', a clause keyword
        /// or the end of the statement, where a multiplication would need its right operand.
        /// </summary>
        public bool HasTopLevelStar { get; internal set; }

        internal bool HasText { get; set; }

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

    /// <summary>The statements (empty ones dropped) and the places where Npgsql and PostgreSQL read the text differently.</summary>
    public sealed class Result
    {
        public List<Statement> Statements { get; } = new();

        /// <summary>"near character N: reason", one per place; the SQL must be rewritten there (a space usually does).</summary>
        public List<string> Ambiguities { get; } = new();
    }

    public static Result Scan(string sql)
    {
        var result = new Result();
        var end = sql.Length;
        var i = 0;
        var ch = '\0';
        var lastChar = '\0';
        var parenthesisLevel = 0;
        var blockCommentLevel = 0;
        int dollarTagStart = 0, dollarTagEnd = 0, literalStart = 0, commentStart = 0, openLiteral = -1;

        // What the port finds, in order; statements are built from it afterwards, so nothing here changes how the
        // state machine (Npgsql's) moves through the text.
        var placeholders = new List<Placeholder>();
        var positionalPlaceholders = new List<int>();
        var boundaries = new List<int>();
        var code = sql.ToCharArray();

        void Ambiguous(int at, string reason) => result.Ambiguities.Add($"near character {at + 1}: {reason}");

        // Literals, comments and placeholders become spaces in the code the keywords are read from.
        void Blank(int from, int to)
        {
            for (var k = Math.Max(0, from); k < Math.Min(to, end); k++)
            {
                code[k] = ' ';
            }
        }

    None:
        if (i >= end)
        {
            goto Finish;
        }

        lastChar = ch;
        ch = sql[i++];

    NoneContinue:
        while (true)
        {
            switch (ch)
            {
                case '/':
                    commentStart = i - 1;
                    goto BlockCommentBegin;
                case '-':
                    goto LineCommentBegin;
                case '\'':
                    goto Quoted;
                case '$':
                    if (!IsIdentifier(lastChar))
                    {
                        goto DollarQuotedStart;
                    }

                    break;
                case '"':
                    goto Quoted;
                case ':':
                    if (lastChar != ':')
                    {
                        goto NamedParamStart;
                    }

                    break;
                case '@':
                    if (lastChar != '@')
                    {
                        goto NamedParamStart;
                    }

                    break;
                case ';':
                    if (parenthesisLevel == 0)
                    {
                        boundaries.Add(i - 1);

                        // As Npgsql: skip white space, then read on with the next character as its own predecessor, so a
                        // statement's first character never starts a placeholder, a dollar quote or E'…' there.
                        while (i < end && char.IsWhiteSpace(sql[i]))
                        {
                            i++;
                        }

                        if (i < end)
                        {
                            var second = i + 1 < end ? sql[i + 1] : '\0';
                            if (sql[i] == '$' && (second == '$' || IsIdentifierStart(second)))
                            {
                                Ambiguous(i, "Npgsql doesn't start a dollar quote at the start of a statement after ';', PostgreSQL does");
                            }
                            else if (sql[i] is 'e' or 'E' && second == '\'')
                            {
                                Ambiguous(i, "Npgsql reads e' at the start of a statement after ';' as a plain string, PostgreSQL as an escaped string");
                            }
                        }

                        ch = i < end ? sql[i] : '\0';
                        goto None;
                    }

                    break;
                case '(':
                    parenthesisLevel++;
                    break;
                case ')':
                    parenthesisLevel--;
                    break;
                case 'e':
                case 'E':
                    if (!IsLetter(lastChar))
                    {
                        // Npgsql starts E'…' after anything but an ASCII letter; PostgreSQL only where a word can start.
                        if (i < end && sql[i] == '\'' && (IsIdentifier(lastChar) || lastChar >= 0x100))
                        {
                            Ambiguous(i - 1, "Npgsql reads e' as an escaped string here, PostgreSQL as the end of a name followed by a string");
                        }

                        literalStart = i - 1;
                        goto EscapedStart;
                    }

                    break;
            }

            if (i >= end)
            {
                goto Finish;
            }

            lastChar = ch;
            ch = sql[i++];
        }

    NamedParamStart:
        if (i < end)
        {
            lastChar = ch;
            ch = sql[i];
            if (IsParamNameChar(ch))
            {
                var prefixAt = i - 1;
                var nameStart = i++;
                while (i < end && IsParamNameChar(sql[i]))
                {
                    i++;
                }

                placeholders.Add(new Placeholder(sql[prefixAt], sql.Substring(nameStart, i - nameStart), prefixAt));
                if (i - nameStart == 1 && sql[nameStart] is 'e' or 'E' && i < end && sql[i] == '\'')
                {
                    // :e'…' is a placeholder and a string to Npgsql, ':' and an escaped string to PostgreSQL.
                    Ambiguous(prefixAt, "Npgsql reads a placeholder named e followed by a string here, PostgreSQL an escaped string");
                }

                Blank(prefixAt, i);
                ch = sql[i - 1];
                if (i >= end)
                {
                    goto Finish;
                }

                lastChar = ch;
                ch = sql[i++];
                goto NoneContinue;
            }

            i++;
            goto NoneContinue;
        }

        goto Finish;

    Quoted:
        {
            // Standard strings ('' doubles a quote: two literals back to back scan the same) and quoted identifiers.
            var quote = ch;
            literalStart = i - 1;
            while (i < end && sql[i] != quote)
            {
                i++;
            }

            if (i < end)
            {
                i++;
                Blank(literalStart, i);
                ch = '\0';
                goto None;
            }

            Blank(literalStart, end);
            goto Finish;
        }

    EscapedStart:
        if (i < end)
        {
            lastChar = ch;
            ch = sql[i++];
            if (ch == '\'')
            {
                goto Escaped;
            }

            goto NoneContinue;
        }

        goto Finish;

    Escaped:
        openLiteral = literalStart;
        while (i < end)
        {
            ch = sql[i++];
            if (ch == '\'')
            {
                goto MaybeConcatenatedEscaped;
            }

            if (ch == '\\')
            {
                if (i >= end)
                {
                    goto Finish;
                }

                i++;
            }
        }

        goto Finish;

    MaybeConcatenatedEscaped:
        // E'…' continued by another '…' after whitespace with a line break is the same escaped string.
        while (i < end)
        {
            ch = sql[i++];
            switch (ch)
            {
                case '\r':
                case '\n':
                    goto MaybeConcatenatedEscaped2;
                case ' ':
                case '\t':
                case '\f':
                    continue;
                default:
                    Blank(literalStart, i - 1);
                    openLiteral = -1;
                    lastChar = '\0';
                    goto NoneContinue;
            }
        }

        goto Finish;

    MaybeConcatenatedEscaped2:
        while (i < end)
        {
            ch = sql[i++];
            switch (ch)
            {
                case '\'':
                    goto Escaped;
                case '-':
                    if (i >= end)
                    {
                        goto Finish;
                    }

                    ch = sql[i++];
                    if (ch == '-')
                    {
                        goto MaybeConcatenatedEscapeAfterComment;
                    }

                    Blank(literalStart, i - 2);
                    openLiteral = -1;
                    lastChar = '\0';
                    goto NoneContinue;
                case ' ':
                case '\t':
                case '\n':
                case '\r':
                case '\f':
                    continue;
                default:
                    Blank(literalStart, i - 1);
                    openLiteral = -1;
                    lastChar = '\0';
                    goto NoneContinue;
            }
        }

        goto Finish;

    MaybeConcatenatedEscapeAfterComment:
        while (i < end)
        {
            ch = sql[i++];
            if (ch == '\r' || ch == '\n')
            {
                goto MaybeConcatenatedEscaped2;
            }
        }

        goto Finish;

    DollarQuotedStart:
        if (lastChar >= 0x100)
        {
            // PostgreSQL continues the name before the '$'; Npgsql (characters up to U+00FF only) may start a string.
            Ambiguous(i - 1, "a '$' right after a character above U+00FF: PostgreSQL reads it as part of a name, Npgsql may start a dollar-quoted string");
        }

        if (i < end)
        {
            ch = sql[i];
            if (ch == '$')
            {
                dollarTagStart = dollarTagEnd = i;
                i++;
                goto DollarQuoted;
            }

            if (IsIdentifierStart(ch))
            {
                dollarTagStart = i;
                i++;
                goto DollarQuotedInFirstDelim;
            }

            if (ch is >= '0' and <= '9')
            {
                positionalPlaceholders.Add(i - 1);
            }

            if (ch >= 0x100)
            {
                // PostgreSQL takes any non-ASCII character into a tag, Npgsql none above U+00FF ($€a$ is a tag to one only).
                Ambiguous(i, "a dollar-quote tag with a character above U+00FF: PostgreSQL reads a dollar-quoted string, Npgsql doesn't");
            }

            lastChar = '$';
            i++;
            goto NoneContinue;
        }

        goto Finish;

    DollarQuotedInFirstDelim:
        while (i < end)
        {
            lastChar = ch;
            ch = sql[i++];
            if (ch == '$')
            {
                dollarTagEnd = i - 1;
                goto DollarQuoted;
            }

            if (!IsDollarTagIdentifier(ch))
            {
                if (ch >= 0x100)
                {
                    Ambiguous(i - 1, "a dollar-quote tag with a character above U+00FF: PostgreSQL reads a dollar-quoted string, Npgsql doesn't");
                }

                goto NoneContinue;
            }
        }

        goto Finish;

    DollarQuoted:
        {
            var tag = sql.Substring(dollarTagStart - 1, dollarTagEnd - dollarTagStart + 2);
            var position = sql.IndexOf(tag, dollarTagEnd + 1, StringComparison.Ordinal);
            if (position == -1)
            {
                Blank(dollarTagStart - 1, end);
                i = end;
                goto Finish;
            }

            i = position + tag.Length;
            Blank(dollarTagStart - 1, i);
            ch = '\0';
            goto None;
        }

    LineCommentBegin:
        if (i < end)
        {
            ch = sql[i++];
            if (ch == '-')
            {
                goto LineComment;
            }

            lastChar = '\0';
            goto NoneContinue;
        }

        goto Finish;

    LineComment:
        commentStart = i - 2;
        while (i < end)
        {
            ch = sql[i++];
            if (ch == '\r' || ch == '\n')
            {
                Blank(commentStart, i - 1);
                goto None;
            }
        }

        Blank(commentStart, end);
        goto Finish;

    BlockCommentBegin:
        while (i < end)
        {
            ch = sql[i++];
            if (ch == '*')
            {
                blockCommentLevel++;
                goto BlockComment;
            }

            if (ch != '/')
            {
                if (blockCommentLevel > 0)
                {
                    goto BlockComment;
                }

                lastChar = '\0';
                goto NoneContinue;
            }
        }

        goto Finish;

    BlockComment:
        while (i < end)
        {
            ch = sql[i++];
            switch (ch)
            {
                case '*':
                    goto BlockCommentEnd;
                case '/':
                    goto BlockCommentBegin;
            }
        }

        goto Finish;

    BlockCommentEnd:
        while (i < end)
        {
            ch = sql[i++];
            if (ch == '/')
            {
                if (--blockCommentLevel > 0)
                {
                    goto BlockComment;
                }

                Blank(commentStart, i);
                goto None;
            }

            if (ch != '*')
            {
                goto BlockComment;
            }
        }

        goto Finish;

    Finish:
        if (blockCommentLevel > 0)
        {
            Blank(commentStart, end);
        }

        if (openLiteral >= 0)
        {
            Blank(openLiteral, end);
        }

        // Statements and their keywords, from the code with literals, comments and placeholders blanked.
        boundaries.Add(end);
        var from = 0;
        var next = 0;
        var nextPositional = 0;
        foreach (var boundary in boundaries)
        {
            var statement = new Statement { Start = from, End = boundary };
            while (next < placeholders.Count && placeholders[next].Start < boundary)
            {
                statement.Placeholders.Add(placeholders[next++]);
            }

            while (nextPositional < positionalPlaceholders.Count && positionalPlaceholders[nextPositional] < boundary)
            {
                statement.HasPositionalPlaceholder = true;
                nextPositional++;
            }

            ReadWords(code, from, boundary, statement);
            if (statement.HasText || statement.Placeholders.Count > 0)
            {
                result.Statements.Add(statement);
            }

            from = boundary + 1;
        }

        return result;
    }

    private static void ReadWords(char[] code, int from, int to, Statement statement)
    {
        var depth = 0;
        string? previous = null;
        for (var k = from; k < to; k++)
        {
            var c = code[k];
            if (!char.IsWhiteSpace(c))
            {
                statement.HasText = true;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == '*' && depth == 0 && !statement.HasTopLevelStar)
            {
                var next = k + 1;
                while (next < to && char.IsWhiteSpace(code[next]))
                {
                    next++;
                }

                var end = next;
                while (end < to && IsWordChar(code[end]))
                {
                    end++;
                }

                statement.HasTopLevelStar = next == to || code[next] == ','
                    || new string(code, next, end - next).ToLowerInvariant() is "from" or "into" or "union" or "intersect" or "except" or "where" or "group" or "having" or "window" or "order" or "limit" or "offset" or "fetch" or "for";
            }
            else if (IsWordStart(c) && (k == from || !IsWordChar(code[k - 1]) && code[k - 1] < 0x80))
            {
                var start = k;
                while (k + 1 < to && IsWordChar(code[k + 1]))
                {
                    k++;
                }

                var word = new string(code, start, k - start + 1).ToLowerInvariant();
                if (word == "join" && previous is "left" or "right" or "full" or "outer"
                    || word is "rollup" or "cube" || word == "sets" && previous == "grouping")
                {
                    statement.MayNullTableColumns = true;
                }

                if (depth == 0)
                {
                    var before = start - 1;
                    while (before >= from && char.IsWhiteSpace(code[before]))
                    {
                        before--;
                    }

                    statement.TopLevelWords.Add(word);
                    statement.TopLevelWordQualified.Add(before >= from && code[before] == '.');
                }

                previous = word;
            }
        }
    }

    /// <summary>
    /// The SQL with each placeholder that names a parameter (any case) replaced by $n, numbered by first appearance as
    /// Npgsql numbers them, and the parameter names in that order: what Npgsql would send, rewritten once at build time.
    /// </summary>
    public static (string Sql, List<string> Order) ToPositional(string sql, Statement statement, ICollection<string> parameters)
    {
        var canonical = new Dictionary<string, string>(parameters.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            if (!canonical.ContainsKey(parameter))
            {
                canonical[parameter] = parameter;
            }
        }

        var order = new List<string>(parameters.Count);
        var positions = new Dictionary<string, int>(parameters.Count, StringComparer.OrdinalIgnoreCase);
        var text = new StringBuilder(statement.End - statement.Start);
        var copied = statement.Start;
        foreach (var placeholder in statement.Placeholders)
        {
            if (!canonical.TryGetValue(placeholder.Name, out var name))
            {
                continue;
            }

            if (!positions.TryGetValue(name, out var index))
            {
                index = order.Count;
                order.Add(name);
                positions[name] = index;
            }

            text.Append(sql, copied, placeholder.Start - copied).Append('$').Append(index + 1);
            copied = placeholder.Start + placeholder.Name.Length + 1;
        }

        text.Append(sql, copied, statement.End - copied);
        return (text.ToString(), order);
    }

    // Npgsql's character classes (SqlQueryParser), kept as they are: matching Npgsql is the point.
    private static bool IsLetter(char ch) => (uint)((ch | 0x20) - 'a') <= 'z' - 'a';

    private static bool IsIdentifierStart(char ch) => (uint)((ch | 0x20) - 'a') <= 'z' - 'a' || ch == '_' || (uint)(ch - 128) <= 127u;

    private static bool IsDollarTagIdentifier(char ch) => (uint)((ch | 0x20) - 'a') <= 'z' - 'a' || (uint)(ch - '0') <= '9' - '0' || ch == '_' || (uint)(ch - 128) <= 127u;

    private static bool IsIdentifier(char ch) => (uint)((ch | 0x20) - 'a') <= 'z' - 'a' || (uint)(ch - '0') <= '9' - '0' || ch == '_' || ch == '$' || (uint)(ch - 128) <= 127u;

    private static bool IsParamNameChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_' || ch == '.';

    // Keyword tracking only.
    private static bool IsWordStart(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';

    private static bool IsWordChar(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '$';
}
