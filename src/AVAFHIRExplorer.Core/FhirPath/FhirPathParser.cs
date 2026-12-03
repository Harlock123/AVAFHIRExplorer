using System.Globalization;
using System.Text;

namespace AVAFHIRExplorer.Core.FhirPath;

/// <summary>A FHIRPath expression, parsed.</summary>
public abstract record Expr;

/// <summary>A literal: a string, number, boolean, date, date-time, time or quantity; or the empty collection <c>{}</c>.</summary>
public sealed record Literal(object? Value, string Type) : Expr;

/// <summary>A name on its own (the start of a path) or after a dot: an element, or a type name.</summary>
public sealed record Member(Expr? Target, string Name) : Expr;

/// <summary>A function call: <c>where(...)</c>, <c>first()</c>, on its target (or the focus).</summary>
public sealed record Call(Expr? Target, string Name, IReadOnlyList<Expr> Args) : Expr;

public sealed record Index(Expr Target, Expr At) : Expr;

public sealed record Binary(string Op, Expr Left, Expr Right) : Expr;

public sealed record Unary(string Op, Expr Operand) : Expr;

/// <summary><c>is</c> and <c>as</c> with a type name.</summary>
public sealed record TypeOp(string Op, Expr Operand, string TypeName) : Expr;

/// <summary><c>$this</c>, <c>$index</c>, <c>$total</c>.</summary>
public sealed record Special(string Name) : Expr;

/// <summary><c>%resource</c>, <c>%context</c>, <c>%ucum</c>…</summary>
public sealed record Variable(string Name) : Expr;

/// <summary>Thrown for an expression that can't be parsed, saying where and why.</summary>
public sealed class FhirPathException(string message) : Exception(message);

/// <summary>
/// Parses FHIRPath (normative release 2.0, the version FHIR R4 uses), with its operator precedence: invocation and
/// indexers, unary signs, multiplication, addition and <c>&amp;</c>, <c>is</c>/<c>as</c>, union <c>|</c>,
/// comparison, equality, membership (<c>in</c>, <c>contains</c>), <c>and</c>, <c>or</c>/<c>xor</c>, <c>implies</c>.
/// </summary>
public sealed class FhirPathParser
{
    private readonly List<Token> _tokens;
    private int _at;

    private enum Kind { Identifier, String, Number, Date, Op, Variable, Special, End }

    private sealed record Token(Kind Kind, string Text, int Position);

    private FhirPathParser(string text)
    {
        _tokens = Lex(text);
    }

    public static Expr Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new FhirPathException("The expression is empty.");
        var p = new FhirPathParser(text);
        var e = p.Expression();
        if (p.Peek.Kind != Kind.End) throw new FhirPathException($"Unexpected \"{p.Peek.Text}\" at {p.Peek.Position + 1}.");
        return e;
    }

    // ───────────────────────────── the lexer ─────────────────────────────

    private static readonly string[] Ops = ["<=", ">=", "!=", "!~", "(", ")", "[", "]", "{", "}", ".", ",", "|", "+", "-", "*", "/", "&", "=", "~", "<", ">"];

    private static List<Token> Lex(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 2;
                continue;
            }
            var start = i;
            if (c == '\'' || c == '`')
            {
                var text = Quoted(s, ref i, c);
                tokens.Add(new Token(c == '\'' ? Kind.String : Kind.Identifier, text, start));
                continue;
            }
            if (c == '@')
            {
                i++;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '-' or ':' or '.' or '+' or 'T' or 'Z')) i++;
                tokens.Add(new Token(Kind.Date, s[(start + 1)..i], start));
                continue;
            }
            if (char.IsDigit(c))
            {
                while (i < s.Length && char.IsDigit(s[i])) i++;
                if (i + 1 < s.Length && s[i] == '.' && char.IsDigit(s[i + 1]))
                {
                    i++;
                    while (i < s.Length && char.IsDigit(s[i])) i++;
                }
                tokens.Add(new Token(Kind.Number, s[start..i], start));
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                tokens.Add(new Token(Kind.Identifier, s[start..i], start));
                continue;
            }
            if (c is '%' or '$')
            {
                i++;
                if (c == '%' && i < s.Length && s[i] is '\'' or '`')
                {
                    var q = s[i];
                    var text = Quoted(s, ref i, q);
                    tokens.Add(new Token(Kind.Variable, text, start));
                    continue;
                }
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '-')) i++;
                tokens.Add(new Token(c == '%' ? Kind.Variable : Kind.Special, s[(start + 1)..i], start));
                continue;
            }
            var op = Ops.FirstOrDefault(o => string.CompareOrdinal(s, i, o, 0, o.Length) == 0);
            if (op == null) throw new FhirPathException($"Unexpected \"{c}\" at {i + 1}.");
            tokens.Add(new Token(Kind.Op, op, start));
            i += op.Length;
        }
        tokens.Add(new Token(Kind.End, "", s.Length));
        return tokens;
    }

    private static string Quoted(string s, ref int i, char quote)
    {
        var start = i;
        var b = new StringBuilder();
        i++;
        while (i < s.Length && s[i] != quote)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                b.Append(s[i] switch
                {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    'f' => '\f',
                    'u' when i + 4 < s.Length => (char)int.Parse(s.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    var x => x,
                });
                if (s[i] == 'u') i += 4;
                i++;
                continue;
            }
            b.Append(s[i++]);
        }
        if (i >= s.Length) throw new FhirPathException($"A quote opened at {start + 1} isn't closed.");
        i++;
        return b.ToString();
    }

    // ───────────────────────────── the grammar ─────────────────────────────

    private Token Peek => _tokens[_at];

    private Token Next() => _tokens[_at++];

    private bool IsOp(string op) => Peek.Kind == Kind.Op && Peek.Text == op;

    private bool IsWord(string word) => Peek.Kind == Kind.Identifier && Peek.Text == word;

    private void Expect(string op)
    {
        if (!IsOp(op)) throw new FhirPathException($"Expected \"{op}\" at {Peek.Position + 1}, found \"{Peek.Text}\".");
        _at++;
    }

    private Expr Expression() => Implies();

    private Expr Implies()
    {
        var e = Or();
        while (IsWord("implies")) { Next(); e = new Binary("implies", e, Or()); }
        return e;
    }

    private Expr Or()
    {
        var e = And();
        while (IsWord("or") || IsWord("xor")) { var op = Next().Text; e = new Binary(op, e, And()); }
        return e;
    }

    private Expr And()
    {
        var e = Membership();
        while (IsWord("and")) { Next(); e = new Binary("and", e, Membership()); }
        return e;
    }

    private Expr Membership()
    {
        var e = Equality();
        while (IsWord("in") || IsWord("contains")) { var op = Next().Text; e = new Binary(op, e, Equality()); }
        return e;
    }

    private Expr Equality()
    {
        var e = Comparison();
        while (Peek.Kind == Kind.Op && Peek.Text is "=" or "~" or "!=" or "!~") { var op = Next().Text; e = new Binary(op, e, Comparison()); }
        return e;
    }

    private Expr Comparison()
    {
        var e = Union();
        while (Peek.Kind == Kind.Op && Peek.Text is "<" or ">" or "<=" or ">=") { var op = Next().Text; e = new Binary(op, e, Union()); }
        return e;
    }

    private Expr Union()
    {
        var e = TypeExpression();
        while (IsOp("|")) { Next(); e = new Binary("|", e, TypeExpression()); }
        return e;
    }

    private Expr TypeExpression()
    {
        var e = Additive();
        while (IsWord("is") || IsWord("as")) { var op = Next().Text; e = new TypeOp(op, e, TypeSpecifier()); }
        return e;
    }

    private string TypeSpecifier()
    {
        if (Peek.Kind != Kind.Identifier) throw new FhirPathException($"Expected a type name at {Peek.Position + 1}.");
        var name = Next().Text;
        while (IsOp(".") && _tokens[_at + 1].Kind == Kind.Identifier) { Next(); name += "." + Next().Text; }
        return name;
    }

    private Expr Additive()
    {
        var e = Multiplicative();
        while (Peek.Kind == Kind.Op && Peek.Text is "+" or "-" or "&") { var op = Next().Text; e = new Binary(op, e, Multiplicative()); }
        return e;
    }

    private Expr Multiplicative()
    {
        var e = UnaryExpression();
        while ((Peek.Kind == Kind.Op && Peek.Text is "*" or "/") || IsWord("div") || IsWord("mod")) { var op = Next().Text; e = new Binary(op, e, UnaryExpression()); }
        return e;
    }

    private Expr UnaryExpression()
    {
        if (Peek.Kind == Kind.Op && Peek.Text is "+" or "-") { var op = Next().Text; return new Unary(op, UnaryExpression()); }
        return Postfix();
    }

    private Expr Postfix()
    {
        var e = Term();
        while (true)
        {
            if (IsOp("."))
            {
                Next();
                if (Peek.Kind != Kind.Identifier) throw new FhirPathException($"Expected a name after \".\" at {Peek.Position + 1}.");
                var name = Next().Text;
                e = IsOp("(") ? new Call(e, name, Arguments()) : new Member(e, name);
            }
            else if (IsOp("["))
            {
                Next();
                var at = Expression();
                Expect("]");
                e = new Index(e, at);
            }
            else return e;
        }
    }

    private List<Expr> Arguments()
    {
        Expect("(");
        var args = new List<Expr>();
        if (!IsOp(")"))
        {
            args.Add(Expression());
            while (IsOp(",")) { Next(); args.Add(Expression()); }
        }
        Expect(")");
        return args;
    }

    private Expr Term()
    {
        var t = Peek;
        switch (t.Kind)
        {
            case Kind.String:
                Next();
                return new Literal(t.Text, "System.String");
            case Kind.Number:
            {
                Next();
                // A quantity: a number and a unit ('mg') or a calendar word (days).
                if (Peek.Kind == Kind.String) return new Literal(new Quantity(decimal.Parse(t.Text, CultureInfo.InvariantCulture), Next().Text), "System.Quantity");
                if (Peek.Kind == Kind.Identifier && Quantity.CalendarUnits.Contains(Peek.Text)) return new Literal(new Quantity(decimal.Parse(t.Text, CultureInfo.InvariantCulture), Next().Text), "System.Quantity");
                return t.Text.Contains('.', StringComparison.Ordinal)
                    ? new Literal(decimal.Parse(t.Text, CultureInfo.InvariantCulture), "System.Decimal")
                    : new Literal(long.Parse(t.Text, CultureInfo.InvariantCulture), "System.Integer");
            }
            case Kind.Date:
                Next();
                if (t.Text.StartsWith('T')) return new Literal(t.Text[1..], "System.Time");
                return new Literal(t.Text, t.Text.Contains('T', StringComparison.Ordinal) ? "System.DateTime" : "System.Date");
            case Kind.Variable:
                Next();
                return new Variable(t.Text);
            case Kind.Special:
                Next();
                return new Special(t.Text);
            case Kind.Identifier:
                Next();
                if (t.Text is "true" or "false" && !IsOp("(")) return new Literal(t.Text == "true", "System.Boolean");
                return IsOp("(") ? new Call(null, t.Text, Arguments()) : new Member(null, t.Text);
            case Kind.Op when t.Text == "(":
            {
                Next();
                var e = Expression();
                Expect(")");
                return e;
            }
            case Kind.Op when t.Text == "{":
                Next();
                Expect("}");
                return new Literal(null, "Empty");
        }
        throw new FhirPathException(t.Kind == Kind.End ? "The expression ends too soon: more is expected after the last part (an operand, or a closing bracket)." : $"Unexpected \"{t.Text}\" at {t.Position + 1}.");
    }
}

/// <summary>A FHIRPath quantity literal: a value and its unit.</summary>
public sealed record Quantity(decimal Value, string Unit)
{
    public static readonly HashSet<string> CalendarUnits = ["year", "years", "month", "months", "week", "weeks", "day", "days", "hour", "hours", "minute", "minutes", "second", "seconds", "millisecond", "milliseconds"];

    public override string ToString() => $"{Value.ToString(CultureInfo.InvariantCulture)} '{Unit}'";
}
