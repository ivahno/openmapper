using System.Globalization;
using System.Text;

namespace OpenAutoMapper.OData.Language;

internal enum Tok
{
    End,
    Ident,
    Str,
    Int,
    Dec,
    Dbl,
    DateTimeOffset,
    Date,
    TimeOfDay,
    Guid,
    Enum,
    Alias,
    LParen,
    RParen,
    Comma,
    Slash,
    Colon,
    Star,
    Minus,
}

/// <summary>
/// Span-based lexer for OData expressions (no regex). Every malformed input is an <see cref="ODataException"/> with a
/// position. Literals: 'string', integers (Int64, else Decimal), decimals, doubles (exponent), Edm.Date
/// (2025-12-01), Edm.DateTimeOffset (2025-12-01T10:00:00Z), Edm.TimeOfDay (13:20:00), Edm.Guid, enum
/// (Namespace.Type'Member'), and @alias references.
/// </summary>
internal sealed class Lexer
{
    private static readonly string[] _dateTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
    ];

    private static readonly string[] _timeFormats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"];

    private readonly string _text;
    private int _pos;

    public Lexer(string text, string target)
    {
        _text = text;
        Target = target;
        Next();
    }

    public string Target { get; }

    public Tok Kind { get; private set; }

    public int Start { get; private set; }

    public int Length { get; private set; }

    /// <summary>A string literal's value, an enum literal's member text, or an alias name (without '@').</summary>
    public string Str { get; private set; } = "";

    /// <summary>The qualified type name of an enum literal.</summary>
    public string EnumType { get; private set; } = "";

    public long Int { get; private set; }

    public decimal Dec { get; private set; }

    public double Dbl { get; private set; }

    public DateTimeOffset DateTimeOffset { get; private set; }

    public DateOnly Date { get; private set; }

    public TimeOnly Time { get; private set; }

    public Guid Guid { get; private set; }

    public ReadOnlySpan<char> Span => _text.AsSpan(Start, Length);

    public bool IsWord(string word) => Kind == Tok.Ident && Span.SequenceEqual(word);

    public ODataException Error(string code, string message) =>
        ODataException.BadRequest(code, $"{message} (position {Start.ToString(CultureInfo.InvariantCulture)}).", Target);

    public void Next()
    {
        var t = _text;
        while (_pos < t.Length && t[_pos] is ' ' or '\t')
        {
            _pos++;
        }

        Start = _pos;
        if (_pos >= t.Length)
        {
            Kind = Tok.End;
            Length = 0;
            return;
        }

        var c = t[_pos];
        switch (c)
        {
            case '(':
                Single(Tok.LParen);
                return;
            case ')':
                Single(Tok.RParen);
                return;
            case ',':
                Single(Tok.Comma);
                return;
            case '/':
                Single(Tok.Slash);
                return;
            case ':':
                Single(Tok.Colon);
                return;
            case '*':
                Single(Tok.Star);
                return;
            case '\'':
                LexString();
                Kind = Tok.Str;
                return;
            case '@':
                LexAlias();
                return;
        }

        if (TryLexGuid())
        {
            return;
        }

        if (char.IsAsciiDigit(c) || (c == '-' && _pos + 1 < t.Length && char.IsAsciiDigit(t[_pos + 1])))
        {
            LexNumberOrTemporal();
            return;
        }

        if (c == '-')
        {
            Single(Tok.Minus);
            return;
        }

        if (char.IsAsciiLetter(c) || c is '_' or '$')
        {
            _pos++;
            while (_pos < t.Length && (char.IsAsciiLetterOrDigit(t[_pos]) || t[_pos] is '_' or '.'))
            {
                _pos++;
            }

            Kind = Tok.Ident;
            Length = _pos - Start;
            if (_pos < t.Length && t[_pos] == '\'')
            {
                if (!Span.Contains('.'))
                {
                    // duration'P1D', binary'…', geography'…': prefixed literals of types this service doesn't support.
                    var prefix = Span.ToString();
                    var start = Start;
                    LexString();
                    Start = start;
                    Length = _pos - start;
                    throw ODataException.NotSupported($"The {prefix} literal", Target);
                }

                // Namespace.EnumType'Member' (or 'Member1,Member2' for flags).
                EnumType = Span.ToString();
                var enumStart = Start;
                LexString();
                Start = enumStart;
                Length = _pos - enumStart;
                Kind = Tok.Enum;
            }

            return;
        }

        Length = 1;
        throw Error("SyntaxError", c < ' ' || c == '\u007f'
            ? $"Control character U+{((int)c).ToString("X4", CultureInfo.InvariantCulture)} is not allowed"
            : $"Unexpected character '{c}'");
    }

    private void Single(Tok kind)
    {
        Kind = kind;
        Length = 1;
        _pos++;
    }

    private void LexString()
    {
        var t = _text;
        _pos++;
        var contentStart = _pos;
        StringBuilder? sb = null;
        while (true)
        {
            if (_pos >= t.Length)
            {
                Length = _pos - Start;
                throw Error("SyntaxError", "Unterminated string literal");
            }

            var c = t[_pos++];
            if (c == '\'')
            {
                if (_pos < t.Length && t[_pos] == '\'')
                {
                    if (sb is null)
                    {
                        sb = new StringBuilder(Math.Max(16, _pos - contentStart));
                        sb.Append(t, contentStart, _pos - 1 - contentStart);
                    }

                    sb.Append('\'');
                    _pos++;
                    continue;
                }

                break;
            }

            if (c < ' ' || c == '\u007f')
            {
                Length = _pos - Start;
                throw Error("InvalidLiteral", $"Control character U+{((int)c).ToString("X4", CultureInfo.InvariantCulture)} is not allowed in a string literal");
            }

            sb?.Append(c);
        }

        Str = sb is null ? t.Substring(contentStart, _pos - 1 - contentStart) : sb.ToString();
        Length = _pos - Start;
    }

    private void LexAlias()
    {
        _pos++;
        var nameStart = _pos;
        while (_pos < _text.Length && (char.IsAsciiLetterOrDigit(_text[_pos]) || _text[_pos] == '_'))
        {
            _pos++;
        }

        Length = _pos - Start;
        if (_pos == nameStart || !char.IsAsciiLetter(_text[nameStart]) && _text[nameStart] != '_')
        {
            throw Error("SyntaxError", "Expected a parameter alias name after '@'");
        }

        Str = _text[nameStart.._pos];
        Kind = Tok.Alias;
    }

    /// <summary>8-4-4-4-12 hex digits not followed by an identifier character.</summary>
    private bool TryLexGuid()
    {
        const int GuidLength = 36;
        if (_pos + GuidLength > _text.Length)
        {
            return false;
        }

        var span = _text.AsSpan(_pos, GuidLength);
        for (var i = 0; i < GuidLength; i++)
        {
            var dash = i is 8 or 13 or 18 or 23;
            if (dash ? span[i] != '-' : !char.IsAsciiHexDigit(span[i]))
            {
                return false;
            }
        }

        if (_pos + GuidLength < _text.Length && (char.IsAsciiLetterOrDigit(_text[_pos + GuidLength]) || _text[_pos + GuidLength] is '_' or '.' or '-'))
        {
            return false;
        }

        Guid = Guid.ParseExact(span, "D");
        _pos += GuidLength;
        Length = GuidLength;
        Kind = Tok.Guid;
        return true;
    }

    private void LexNumberOrTemporal()
    {
        var t = _text;
        var negative = t[_pos] == '-';
        var p = _pos + (negative ? 1 : 0);
        var digitsStart = p;
        while (p < t.Length && char.IsAsciiDigit(t[p]))
        {
            p++;
        }

        var digits = p - digitsStart;
        if (!negative && digits == 4 && p < t.Length && t[p] == '-')
        {
            LexDateOrDateTime();
            return;
        }

        if (!negative && digits == 2 && p < t.Length && t[p] == ':')
        {
            while (p < t.Length && (char.IsAsciiDigit(t[p]) || t[p] is ':' or '.'))
            {
                p++;
            }

            _pos = p;
            Length = p - Start;
            // OData's hours are 00-23 (.NET would read 24:00 as midnight).
            if (Span[0] > '2' || (Span[0] == '2' && Span[1] > '3')
                || !TimeOnly.TryParseExact(Span, _timeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                throw Error("InvalidLiteral", $"Invalid Edm.TimeOfDay literal '{Span}' (expected e.g. 13:20:00)");
            }

            Time = time;
            Kind = Tok.TimeOfDay;
            return;
        }

        var isDecimal = p < t.Length && t[p] == '.';
        if (isDecimal)
        {
            p++;
            var fractionStart = p;
            while (p < t.Length && char.IsAsciiDigit(t[p]))
            {
                p++;
            }

            if (p == fractionStart)
            {
                _pos = p;
                Length = p - Start;
                throw Error("InvalidLiteral", "Invalid decimal literal");
            }
        }

        var isDouble = false;
        if (p < t.Length && t[p] is 'e' or 'E')
        {
            var e = p + 1;
            if (e < t.Length && t[e] is '+' or '-')
            {
                e++;
            }

            var exponentStart = e;
            while (e < t.Length && char.IsAsciiDigit(t[e]))
            {
                e++;
            }

            if (e > exponentStart)
            {
                isDouble = true;
                p = e;
            }
        }

        if (p < t.Length && (char.IsAsciiLetter(t[p]) || t[p] is '.' or '_'))
        {
            _pos = p + 1;
            Length = _pos - Start;
            throw Error("InvalidLiteral", $"Invalid numeric literal '{Span}'");
        }

        _pos = p;
        Length = p - Start;
        if (isDouble)
        {
            if (!double.TryParse(Span, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
            {
                throw Error("InvalidLiteral", "Double literal out of range");
            }

            Dbl = d;
            Kind = Tok.Dbl;
        }
        else if (!isDecimal && long.TryParse(Span, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
        {
            Int = l;
            Kind = Tok.Int;
        }
        else
        {
            // A decimal literal, or an integer beyond Edm.Int64 (a decimal by the grammar).
            if (Length > 40 || !decimal.TryParse(Span, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dec))
            {
                throw Error("InvalidLiteral", "Decimal literal out of range");
            }

            Dec = dec;
            Kind = Tok.Dec;
        }
    }

    private void LexDateOrDateTime()
    {
        var t = _text;
        var p = _pos;
        while (p < t.Length && t[p] is not (' ' or '\t' or ',' or ')'))
        {
            p++;
        }

        _pos = p;
        Length = p - Start;
        var s = Span;
        if (s.Length == 10)
        {
            if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw Error("InvalidLiteral", $"Invalid Edm.Date literal '{s}'");
            }

            Date = date;
            Kind = Tok.Date;
            return;
        }

        var styles = s.EndsWith("Z", StringComparison.Ordinal) ? DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal : DateTimeStyles.None;
        if (!DateTimeOffset.TryParseExact(s, _dateTimeFormats, CultureInfo.InvariantCulture, styles, out var value))
        {
            throw Error("InvalidLiteral", $"Invalid Edm.DateTimeOffset literal '{s}' (expected e.g. 2026-01-02T03:04:05Z; encode '+' as %2B)");
        }

        DateTimeOffset = value;
        Kind = Tok.DateTimeOffset;
    }

    public void Expect(Tok kind, string what)
    {
        if (Kind != kind)
        {
            throw Error("SyntaxError", $"Expected {what}");
        }

        Next();
    }

    public void ExpectWord(string word)
    {
        if (!IsWord(word))
        {
            throw Error("SyntaxError", $"Expected '{word}'");
        }

        Next();
    }

    public void ExpectEnd()
    {
        if (Kind != Tok.End)
        {
            throw Error("SyntaxError", $"Unexpected '{Span}'");
        }
    }

    public string TakeIdentifier(string what)
    {
        if (Kind != Tok.Ident)
        {
            throw Error("SyntaxError", $"Expected {what}");
        }

        var s = Span.ToString();
        Next();
        return s;
    }
}
