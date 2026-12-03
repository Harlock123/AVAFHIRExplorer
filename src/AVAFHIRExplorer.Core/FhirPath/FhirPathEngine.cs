using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core.FhirPath;

/// <summary>
/// An item in a FHIRPath collection: a piece of a resource's JSON with its FHIR type (from the R4 definitions), or a
/// value a literal or function made. Knows where it is ("Patient.name[0].family") and which resource it's in.
/// </summary>
public sealed class Node
{
    internal Node(JsonNode? json, object? literal, string type, string name, Position? at, FhirResource? resource, string path, JsonNode? extensions = null)
    {
        Json = json;
        Literal = literal;
        Type = type;
        Name = name;
        At = at;
        Resource = resource;
        Path = path;
        Extensions = extensions;
    }

    /// <summary>The JSON, for an item read from a resource.</summary>
    public JsonNode? Json { get; }

    /// <summary>The value, for an item a literal or a function made (string, long, decimal, bool, date text, Quantity).</summary>
    public object? Literal { get; }

    /// <summary>The FHIR type ("HumanName", "date", "Patient"), or "System.String" and so on for made values; "" when unknown.</summary>
    public string Type { get; }

    public string Name { get; }

    /// <summary>Where its children are in the definitions.</summary>
    public Position? At { get; }

    public FhirResource? Resource { get; }

    /// <summary>Its path from the resource: "Patient.name[0].family".</summary>
    public string Path { get; }

    /// <summary>A primitive's id and extensions (FHIR JSON's "_name").</summary>
    internal JsonNode? Extensions { get; }

    public static Node Of(FhirResource r) => new(r.Json, null, r.Type, r.Type, R4.Root(r.Type), r, r.Type);

    internal static Node Make(object? value, string type) => new(null, value, type, "", null, null, "");

    public bool IsResource => Json is JsonObject o && o["resourceType"] is not null && R4.IsResource(Type);

    /// <summary>The value of a primitive (string, long, decimal, bool, date text, Quantity), or null for a complex item.</summary>
    public object? Value
    {
        get
        {
            if (Literal != null) return Literal;
            if (Json is not JsonValue v) return null;
            switch (v.GetValueKind())
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Number:
                    if (Type is "integer" or "positiveInt" or "unsignedInt" or "System.Integer" && v.TryGetValue<long>(out var l)) return l;
                    return v.TryGetValue<decimal>(out var d) ? d : v.GetValue<double>();
                default:
                    return v.ToString();
            }
        }
    }

    /// <summary>The item as text: a primitive's value, or its JSON.</summary>
    public string Text => Value switch
    {
        null => Json?.ToJsonString() ?? "",
        bool b => b ? "true" : "false",
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double x => x.ToString(CultureInfo.InvariantCulture),
        var o => o.ToString() ?? "",
    };

    public override string ToString() => $"{Path} ({Type}) {Text}";
}

/// <summary>
/// Evaluates FHIRPath against resources: the paths, operators and functions the R4 specification's search parameters
/// and invariants use, and the rest of FHIRPath 2.0's common functions. <c>resolve()</c> finds references among the
/// open files through a <see cref="FhirLibrary"/>; <c>memberOf()</c> checks the value sets the definitions list.
/// </summary>
public sealed class FhirPathEngine(FhirLibrary? library = null)
{
    private static readonly Dictionary<string, Expr> Cache = new(StringComparer.Ordinal);

    public FhirLibrary? Library { get; } = library;

    /// <summary>The parsed expression, cached.</summary>
    public static Expr Compile(string expression)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(expression, out var e)) return e;
            e = FhirPathParser.Parse(expression);
            if (Cache.Count > 4000) Cache.Clear();
            Cache[expression] = e;
            return e;
        }
    }

    /// <summary>Evaluates an expression against a resource.</summary>
    public List<Node> Evaluate(FhirResource resource, string expression) => Evaluate(Node.Of(resource), Compile(expression));

    public List<Node> Evaluate(Node focus, Expr expression, Node? rootResource = null)
    {
        var root = rootResource ?? focus;
        var ctx = new Context(this, [focus], root, new Dictionary<string, List<Node>>
        {
            ["resource"] = [root],
            ["rootResource"] = [root],
            ["context"] = [focus],
            ["ucum"] = [Node.Make("http://unitsofmeasure.org", "System.String")],
            ["sct"] = [Node.Make("http://snomed.info/sct", "System.String")],
            ["loinc"] = [Node.Make("http://loinc.org", "System.String")],
        });
        return Eval(expression, [focus], ctx);
    }

    /// <summary>Whether an expression is true of a resource (empty counts as true, as invariants read it).</summary>
    public bool? Test(Node focus, string expression, Node? root = null)
    {
        var r = Evaluate(focus, Compile(expression), root);
        return ToBool(r);
    }

    private sealed record Context(FhirPathEngine Engine, List<Node> This, Node Root, Dictionary<string, List<Node>> Vars, int Index = 0, List<Node>? Total = null)
    {
        public Context With(List<Node> self, int index) => this with { This = self, Index = index };
    }

    // ───────────────────────────── evaluation ─────────────────────────────

    private List<Node> Eval(Expr e, List<Node> focus, Context ctx)
    {
        switch (e)
        {
            case Literal l:
                return l.Value == null ? [] : [Node.Make(l.Value, l.Type)];
            case Special s:
                return s.Name switch
                {
                    "this" => ctx.This,
                    "index" => [Node.Make((long)ctx.Index, "System.Integer")],
                    "total" => ctx.Total ?? [],
                    _ => throw new FhirPathException($"${s.Name} isn't a FHIRPath special variable."),
                };
            case Variable v:
                if (ctx.Vars.TryGetValue(v.Name, out var value)) return value;
                if (v.Name.StartsWith("vs-", StringComparison.Ordinal)) return [Node.Make("http://hl7.org/fhir/ValueSet/" + v.Name[3..], "System.String")];
                if (v.Name.StartsWith("ext-", StringComparison.Ordinal)) return [Node.Make("http://hl7.org/fhir/StructureDefinition/" + v.Name[4..], "System.String")];
                throw new FhirPathException($"%{v.Name} isn't a known variable.");
            case Member m:
            {
                var input = m.Target != null ? Eval(m.Target, focus, ctx) : focus;
                var result = new List<Node>();
                foreach (var n in input)
                {
                    // A type name at the start of a path filters (Patient.name on a Patient).
                    if (m.Target == null && n.IsResource && char.IsUpper(m.Name[0]) && R4.IsResource(m.Name) || m.Target == null && char.IsUpper(m.Name[0]) && R4.Type(m.Name) != null && n.Path == n.Type)
                    {
                        if (R4.Is(n.Type, m.Name)) result.Add(n);
                        continue;
                    }
                    result.AddRange(Children(n, m.Name));
                }
                return result;
            }
            case Index ix:
            {
                var input = Eval(ix.Target, focus, ctx);
                var at = Eval(ix.At, ctx.This, ctx);
                if (at.Count != 1 || at[0].Value is not long i) throw new FhirPathException("An index must be a whole number.");
                return i >= 0 && i < input.Count ? [input[(int)i]] : [];
            }
            case Unary u:
            {
                var x = Eval(u.Operand, focus, ctx);
                if (u.Op == "+") return x;
                return x.Select(n => n.Value switch
                {
                    long l => Node.Make(-l, "System.Integer"),
                    decimal d => Node.Make(-d, "System.Decimal"),
                    Quantity q => Node.Make(q with { Value = -q.Value }, "System.Quantity"),
                    _ => throw new FhirPathException("Only numbers can be negated."),
                }).ToList();
            }
            case TypeOp t:
            {
                var x = Eval(t.Operand, focus, ctx);
                if (t.Op == "is")
                {
                    if (x.Count == 0) return [];
                    if (x.Count > 1) throw new FhirPathException("\"is\" needs a single item.");
                    return [Bool(IsType(x[0], t.TypeName))];
                }
                return x.Where(n => IsType(n, t.TypeName)).ToList();
            }
            case Binary b:
                return Operate(b, focus, ctx);
            case Call c:
                return Function(c, c.Target != null ? Eval(c.Target, focus, ctx) : focus, ctx);
        }
        throw new FhirPathException($"Can't evaluate {e}.");
    }

    // ───────────────────────────── navigation ─────────────────────────────

    /// <summary>A node's children with a name: the JSON property, a choice element by its base name ("value" finds valueQuantity), or a primitive's extensions.</summary>
    private static IEnumerable<Node> Children(Node n, string name)
    {
        if (n.Json is JsonValue && n.Extensions is JsonObject ext)
        {
            if (ext[name] is { } x) foreach (var c in Items(n, x, name, "Extension", null)) yield return c;
            yield break;
        }
        if (n.Json is not JsonObject o) yield break;
        if (o[name] is { } direct && name != "resourceType")
        {
            var (type, at) = TypeOf(n, name, direct);
            foreach (var c in Items(n, direct, name, type, at, o["_" + name])) yield return c;
            yield break;
        }
        if (o["_" + name] is { } onlyExtensions)
        {
            var (type, _) = TypeOf(n, name, null);
            foreach (var c in Items(n, null, name, type, null, onlyExtensions)) yield return c;
            yield break;
        }
        // A choice element by its base name.
        if (n.At is { } at0)
            foreach (var def in at0.Type.ChildrenOf(at0.Path))
            {
                if (!def.IsChoice || def.BaseName != name) continue;
                foreach (var t in def.TypeCodes)
                {
                    var prop = name + char.ToUpperInvariant(t[0]) + t[1..];
                    if (o[prop] is { } v)
                        foreach (var c in Items(n, v, prop, t, R4.Into(at0, def, t), o["_" + prop])) yield return c;
                }
            }
    }

    private static (string Type, Position? At) TypeOf(Node parent, string name, JsonNode? value)
    {
        if (value is JsonObject inner && (string?)inner["resourceType"] is { } rt) return (rt, R4.Root(rt));
        if (value is JsonArray arr && arr.FirstOrDefault() is JsonObject first && (string?)first["resourceType"] is { } rt2) return (rt2, R4.Root(rt2));
        if (parent.At is { } at && R4.Child(at, name) is { } found)
            return (found.Type, R4.Into(at, found.Element, found.Type));
        return (value switch
        {
            JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => "decimal",
            JsonValue => "string",
            _ => "",
        }, null);
    }

    private static IEnumerable<Node> Items(Node parent, JsonNode? value, string name, string type, Position? at, JsonNode? extensions = null)
    {
        var path = $"{parent.Path}.{name}";
        if (value is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++)
            {
                var ex = extensions is JsonArray ea && i < ea.Count ? ea[i] : null;
                var item = a[i];
                if (item is JsonObject io && (string?)io["resourceType"] is { } rt)
                {
                    yield return new Node(item, null, rt, name, R4.Root(rt), new FhirResource(i + 1, io, null), $"{path}[{i}]");
                    continue;
                }
                if (item == null && ex == null) continue;
                yield return new Node(item, null, type, name, at, parent.Resource, $"{path}[{i}]", ex);
            }
        }
        else if (value is JsonObject obj && (string?)obj["resourceType"] is { } rt)
            yield return new Node(value, null, rt, name, R4.Root(rt), new FhirResource(1, obj, null), path);
        else if (value != null || extensions != null)
            yield return new Node(value, null, type, name, at, parent.Resource, path, extensions);
    }

    private static IEnumerable<Node> AllChildren(Node n)
    {
        if (n.Json is JsonValue && n.Extensions is JsonObject ext)
        {
            foreach (var (k, _) in ext) foreach (var c in Children(n, k)) yield return c;
            yield break;
        }
        if (n.Json is not JsonObject o) yield break;
        foreach (var (k, _) in o)
        {
            if (k == "resourceType" || k.StartsWith('_') && o.ContainsKey(k[1..])) continue;
            foreach (var c in Children(n, k.StartsWith('_') ? k[1..] : k)) yield return c;
        }
    }

    // ───────────────────────────── types ─────────────────────────────

    private static readonly Dictionary<string, string> SystemOf = new(StringComparer.Ordinal)
    {
        ["boolean"] = "Boolean", ["string"] = "String", ["code"] = "String", ["id"] = "String", ["uri"] = "String", ["url"] = "String",
        ["canonical"] = "String", ["markdown"] = "String", ["oid"] = "String", ["uuid"] = "String", ["base64Binary"] = "String",
        ["xhtml"] = "String", ["integer"] = "Integer", ["positiveInt"] = "Integer", ["unsignedInt"] = "Integer", ["decimal"] = "Decimal",
        ["date"] = "Date", ["dateTime"] = "DateTime", ["instant"] = "DateTime", ["time"] = "Time", ["Quantity"] = "Quantity",
        ["Age"] = "Quantity", ["Duration"] = "Quantity", ["Distance"] = "Quantity", ["Count"] = "Quantity", ["SimpleQuantity"] = "Quantity", ["MoneyQuantity"] = "Quantity",
    };

    private static bool IsType(Node n, string typeName)
    {
        var t = typeName.StartsWith("FHIR.", StringComparison.Ordinal) ? typeName[5..] : typeName;
        if (t.StartsWith("System.", StringComparison.Ordinal))
            return n.Type == t || SystemOf.TryGetValue(n.Type, out var s) && "System." + s == t;
        if (n.Type == t) return true;
        if (n.Type.StartsWith("System.", StringComparison.Ordinal)) return n.Type[7..] == t;
        return R4.Is(n.Type, t);
    }

    /// <summary>The kind of value a primitive is, for comparing: String, Integer, Decimal, Boolean, Date, DateTime, Time, Quantity.</summary>
    private static string Kind(Node n)
    {
        if (n.Type.StartsWith("System.", StringComparison.Ordinal)) return n.Type[7..];
        if (SystemOf.TryGetValue(n.Type, out var s)) return s;
        return n.Value switch
        {
            bool => "Boolean",
            long => "Integer",
            decimal or double => "Decimal",
            string => "String",
            _ => "",
        };
    }

    private static Quantity? QuantityOf(Node n)
    {
        if (n.Literal is Quantity q) return q;
        if (n.Json is JsonObject o && Kind(n) == "Quantity" && o["value"] is JsonValue v && v.TryGetValue<decimal>(out var value))
            return new Quantity(value, (string?)o["code"] ?? (string?)o["unit"] ?? "");
        return null;
    }

    // ───────────────────────────── operators ─────────────────────────────

    private static Node Bool(bool b) => Node.Make(b, "System.Boolean");

    /// <summary>A collection as a boolean: empty is unknown (null), a single boolean is itself, any other single item is true.</summary>
    public static bool? ToBool(List<Node> c)
    {
        if (c.Count == 0) return null;
        if (c.Count > 1) throw new FhirPathException($"Expected a single true or false, but there are {c.Count} items.");
        return c[0].Value is bool b ? b : true;
    }

    private List<Node> Operate(Binary b, List<Node> focus, Context ctx)
    {
        switch (b.Op)
        {
            case "and":
            {
                var l = ToBool(Eval(b.Left, focus, ctx));
                if (l == false) return [Bool(false)];
                var r = ToBool(Eval(b.Right, focus, ctx));
                if (r == false) return [Bool(false)];
                return l == true && r == true ? [Bool(true)] : [];
            }
            case "or":
            {
                var l = ToBool(Eval(b.Left, focus, ctx));
                if (l == true) return [Bool(true)];
                var r = ToBool(Eval(b.Right, focus, ctx));
                if (r == true) return [Bool(true)];
                return l == false && r == false ? [Bool(false)] : [];
            }
            case "xor":
            {
                var l = ToBool(Eval(b.Left, focus, ctx));
                var r = ToBool(Eval(b.Right, focus, ctx));
                return l == null || r == null ? [] : [Bool(l != r)];
            }
            case "implies":
            {
                var l = ToBool(Eval(b.Left, focus, ctx));
                if (l == false) return [Bool(true)];
                var r = ToBool(Eval(b.Right, focus, ctx));
                if (r == true) return [Bool(true)];
                return l == true && r == false ? [Bool(false)] : [];
            }
        }
        var left = Eval(b.Left, focus, ctx);
        var right = Eval(b.Right, focus, ctx);
        switch (b.Op)
        {
            case "|":
                return Distinct(left.Concat(right));
            case "=" or "!=":
            {
                var eq = Equal(left, right, equivalent: false);
                return eq == null ? [] : [Bool(b.Op == "=" ? eq.Value : !eq.Value)];
            }
            case "~" or "!~":
            {
                var eq = Equal(left, right, equivalent: true) ?? (left.Count == 0 && right.Count == 0);
                return [Bool(b.Op == "~" ? eq : !eq)];
            }
            case "<" or ">" or "<=" or ">=":
            {
                if (left.Count == 0 || right.Count == 0) return [];
                if (left.Count > 1 || right.Count > 1) throw new FhirPathException($"\"{b.Op}\" compares single items.");
                var c = Compare(left[0], right[0]);
                if (c == null) return [];
                return [Bool(b.Op switch { "<" => c < 0, ">" => c > 0, "<=" => c <= 0, _ => c >= 0 })];
            }
            case "in":
                return left.Count == 0 ? [] : left.Count > 1 ? throw new FhirPathException("\"in\" needs a single item on its left.") : [Bool(right.Any(r => Equal([left[0]], [r], false) == true))];
            case "contains":
                return right.Count == 0 ? [] : right.Count > 1 ? throw new FhirPathException("\"contains\" needs a single item on its right.") : [Bool(left.Any(l => Equal([l], [right[0]], false) == true))];
            case "&":
                return [Node.Make((left.FirstOrDefault()?.Text ?? "") + (right.FirstOrDefault()?.Text ?? ""), "System.String")];
            default:
                return Arithmetic(b.Op, left, right);
        }
    }

    private static List<Node> Arithmetic(string op, List<Node> left, List<Node> right)
    {
        if (left.Count == 0 || right.Count == 0) return [];
        if (left.Count > 1 || right.Count > 1) throw new FhirPathException($"\"{op}\" works on single items.");
        var (l, r) = (left[0], right[0]);
        if (op == "+" && l.Value is string ls && r.Value is string rs) return [Node.Make(ls + rs, "System.String")];
        var lk = Kind(l);
        if (lk is "Date" or "DateTime" && r.Value is Quantity q && op is "+" or "-")
            return DateAdd(l.Text, op == "+" ? q.Value : -q.Value, q.Unit, lk) is { } moved ? [Node.Make(moved, "System." + lk)] : [];
        var a = Number(l);
        var c = Number(r);
        if (a == null || c == null) throw new FhirPathException($"\"{op}\" needs numbers.");
        var integers = l.Value is long && r.Value is long;
        switch (op)
        {
            case "+": return [Num(a.Value + c.Value, integers)];
            case "-": return [Num(a.Value - c.Value, integers)];
            case "*": return [Num(a.Value * c.Value, integers)];
            case "/": return c == 0 ? [] : [Node.Make(a.Value / c.Value, "System.Decimal")];
            case "div": return c == 0 ? [] : [Num(Math.Truncate(a.Value / c.Value), integers)];
            case "mod": return c == 0 ? [] : [Num(a.Value % c.Value, integers)];
        }
        throw new FhirPathException($"\"{op}\" isn't an operator.");
    }

    private static Node Num(decimal d, bool integer) => integer ? Node.Make((long)d, "System.Integer") : Node.Make(d, "System.Decimal");

    private static decimal? Number(Node n) => n.Value switch
    {
        long l => l,
        decimal d => d,
        double x => (decimal)x,
        _ => null,
    };

    private static string? DateAdd(string date, decimal amount, string unit, string kind)
    {
        var precision = date.Length;
        if (!DateTime.TryParse(date.Length == 4 ? date + "-01-01" : date.Length == 7 ? date + "-01" : date, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)) return null;
        var n = (int)amount;
        d = unit.TrimEnd('s') switch
        {
            "year" or "a" => d.AddYears(n),
            "month" or "mo" => d.AddMonths(n),
            "week" or "wk" => d.AddDays(7 * n),
            "day" or "d" => d.AddDays(n),
            "hour" or "h" => d.AddHours(n),
            "minute" or "min" => d.AddMinutes(n),
            "second" or "s" => d.AddSeconds((double)amount),
            _ => d,
        };
        return kind == "Date" ? d.ToString(precision switch { 4 => "yyyy", 7 => "yyyy-MM", _ => "yyyy-MM-dd" }, CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    /// <summary>FHIRPath equality of two collections: null when either is empty (or dates of different precision can't be told apart).</summary>
    private static bool? Equal(List<Node> a, List<Node> b, bool equivalent)
    {
        if (a.Count == 0 || b.Count == 0) return equivalent ? a.Count == 0 && b.Count == 0 : null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var e = equivalent ? Equivalent(a[i], b[i]) : ItemEqual(a[i], b[i]);
            if (e != true) return e;
        }
        return true;
    }

    private static bool? ItemEqual(Node a, Node b)
    {
        var (av, bv) = (a.Value, b.Value);
        if (av == null || bv == null)
        {
            if (QuantityOf(a) is { } qa && QuantityOf(b) is { } qb) return qa.Value == qb.Value && qa.Unit == qb.Unit;
            if (av != null || bv != null) return false;
            return JsonNode.DeepEquals(Strip(a.Json), Strip(b.Json));
        }
        var (ak, bk) = (Kind(a), Kind(b));
        if (ak is "Date" or "DateTime" or "Time" || bk is "Date" or "DateTime" or "Time")
        {
            var c = DateCompare(a.Text, b.Text);
            return c == null ? null : c == 0;
        }
        if (Number(a) is { } x && Number(b) is { } y) return x == y;
        return Equals(av, bv) || av is string s1 && bv is string s2 && s1 == s2;
    }

    private static JsonNode? Strip(JsonNode? n) => n;

    private static bool Equivalent(Node a, Node b)
    {
        if (a.Value is string s1 && b.Value is string s2)
            return string.Equals(Normal(s1), Normal(s2), StringComparison.OrdinalIgnoreCase);
        if (Number(a) is { } x && Number(b) is { } y)
        {
            var places = Math.Min(Places(x), Places(y));
            return Math.Round(x, places) == Math.Round(y, places);
        }
        if (Kind(a) is "Date" or "DateTime" && Kind(b) is "Date" or "DateTime")
            return DateCompare(a.Text, b.Text) == 0 && a.Text.Length == b.Text.Length;
        return ItemEqual(a, b) == true;

        static string Normal(string s) => Regex.Replace(s.Trim(), @"\s+", " ");
        static int Places(decimal d) => BitConverter.GetBytes(decimal.GetBits(d)[3])[2];
    }

    private static int? Compare(Node a, Node b)
    {
        var (ak, bk) = (Kind(a), Kind(b));
        if (ak is "Date" or "DateTime" or "Time" || bk is "Date" or "DateTime" or "Time") return DateCompare(a.Text, b.Text);
        if (Number(a) is { } x && Number(b) is { } y) return x.CompareTo(y);
        if (QuantityOf(a) is { } qa && QuantityOf(b) is { } qb) return qa.Unit == qb.Unit ? qa.Value.CompareTo(qb.Value) : null;
        if (a.Value is string s1 && b.Value is string s2) return string.CompareOrdinal(s1, s2);
        throw new FhirPathException($"Can't compare {a.Type} with {b.Type}.");
    }

    /// <summary>Compares dates, date-times or times written in ISO form, to the precision both have: null when one is more precise and they agree as far as the other goes.</summary>
    internal static int? DateCompare(string a, string b)
    {
        var (x, y) = (Canonical(a), Canonical(b));
        var n = Math.Min(x.Length, y.Length);
        var c = string.CompareOrdinal(x, 0, y, 0, n);
        if (c != 0) return Math.Sign(c);
        return x.Length == y.Length ? 0 : null;
    }

    /// <summary>A date-time brought to UTC (when it has a zone) and without separators, so its text compares in time order.</summary>
    private static string Canonical(string s)
    {
        if (s.Length > 10 && (s.EndsWith('Z') || Regex.IsMatch(s, @"[+-]\d{2}:\d{2}$")) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            var utc = dto.UtcDateTime;
            var digits = s.Contains('.', StringComparison.Ordinal) ? "yyyyMMddHHmmssfff" : s.Count(c => c == ':') >= 3 ? "yyyyMMddHHmmss" : "yyyyMMddHHmm";
            return utc.ToString(digits, CultureInfo.InvariantCulture);
        }
        return new string(s.TakeWhile(c => c != '+' && c != 'Z').Where(char.IsDigit).ToArray());
    }

    private static List<Node> Distinct(IEnumerable<Node> items)
    {
        var list = new List<Node>();
        foreach (var n in items)
            if (!list.Any(x => ItemEqual(x, n) == true)) list.Add(n);
        return list;
    }

    // ───────────────────────────── functions ─────────────────────────────

    private List<Node> Arg(Call c, int i, Context ctx) => i < c.Args.Count ? Eval(c.Args[i], ctx.This, ctx) : [];

    private string? StringArg(Call c, int i, Context ctx) => Arg(c, i, ctx).FirstOrDefault()?.Text;

    private void Args(Call c, int min, int max)
    {
        if (c.Args.Count < min || c.Args.Count > max)
            throw new FhirPathException($"{c.Name}() takes {(min == max ? $"{min}" : $"{min} to {max}")} argument{(max == 1 ? "" : "s")}.");
    }

    /// <summary>Runs a lambda argument (where, select, all…) for each item, with $this and $index set.</summary>
    private IEnumerable<(Node Item, List<Node> Result)> Each(List<Node> input, Expr lambda, Context ctx)
    {
        for (var i = 0; i < input.Count; i++)
            yield return (input[i], Eval(lambda, [input[i]], ctx.With([input[i]], i)));
    }

    private static string Str(Node n) => n.Value as string ?? throw new FhirPathException($"Expected text, but {n.Path} is {n.Type}.");

    private static List<Node> One(List<Node> input, string name)
    {
        if (input.Count > 1) throw new FhirPathException($"{name}() works on a single item, but there are {input.Count}.");
        return input;
    }

    private List<Node> Function(Call c, List<Node> input, Context ctx)
    {
        switch (c.Name)
        {
            // Existence.
            case "empty": Args(c, 0, 0); return [Bool(input.Count == 0)];
            case "exists":
                Args(c, 0, 1);
                return [Bool(c.Args.Count == 0 ? input.Count > 0 : Each(input, c.Args[0], ctx).Any(x => ToBool(x.Result) == true))];
            case "all":
                Args(c, 1, 1);
                return [Bool(Each(input, c.Args[0], ctx).All(x => ToBool(x.Result) == true))];
            case "allTrue": return [Bool(input.All(n => n.Value is true))];
            case "anyTrue": return [Bool(input.Any(n => n.Value is true))];
            case "allFalse": return [Bool(input.All(n => n.Value is false))];
            case "anyFalse": return [Bool(input.Any(n => n.Value is false))];
            case "subsetOf": return [Bool(input.All(n => Arg(c, 0, ctx).Any(o => ItemEqual(n, o) == true)))];
            case "supersetOf": return [Bool(Arg(c, 0, ctx).All(o => input.Any(n => ItemEqual(n, o) == true)))];
            case "count": return [Node.Make((long)input.Count, "System.Integer")];
            case "distinct": return Distinct(input);
            case "isDistinct": return [Bool(Distinct(input).Count == input.Count)];
            case "hasValue": return [Bool(input.Count == 1 && input[0].Value != null)];
            case "getValue": return input.Count == 1 && input[0].Value != null ? [Node.Make(input[0].Value, "System." + Kind(input[0]))] : [];

            // Filtering and projection.
            case "where":
                Args(c, 1, 1);
                return Each(input, c.Args[0], ctx).Where(x => ToBool(x.Result) == true).Select(x => x.Item).ToList();
            case "select":
                Args(c, 1, 1);
                return Each(input, c.Args[0], ctx).SelectMany(x => x.Result).ToList();
            case "repeat":
            {
                Args(c, 1, 1);
                var result = new List<Node>();
                var queue = new Queue<Node>(input);
                while (queue.Count > 0 && result.Count < 10000)
                {
                    var n = queue.Dequeue();
                    foreach (var x in Eval(c.Args[0], [n], ctx.With([n], 0)))
                    {
                        if (result.Any(r => ReferenceEquals(r.Json, x.Json) && x.Json != null)) continue;
                        result.Add(x);
                        queue.Enqueue(x);
                    }
                }
                return result;
            }
            case "ofType":
                Args(c, 1, 1);
                return input.Where(n => IsType(n, TypeName(c.Args[0]))).ToList();
            case "is":
                Args(c, 1, 1);
                return input.Count == 0 ? [] : [Bool(IsType(One(input, "is")[0], TypeName(c.Args[0])))];
            case "as":
                Args(c, 1, 1);
                return input.Where(n => IsType(n, TypeName(c.Args[0]))).ToList();

            // Subsetting.
            case "first": return input.Take(1).ToList();
            case "last": return input.Count > 0 ? [input[^1]] : [];
            case "tail": return input.Skip(1).ToList();
            case "skip": return input.Skip((int)(Number(Arg(c, 0, ctx).Single()) ?? 0)).ToList();
            case "take": return input.Take((int)(Number(Arg(c, 0, ctx).Single()) ?? 0)).ToList();
            case "single": return input.Count > 1 ? throw new FhirPathException("single() found more than one item.") : input;
            case "intersect": { var other = Arg(c, 0, ctx); return Distinct(input.Where(n => other.Any(o => ItemEqual(n, o) == true))); }
            case "exclude": { var other = Arg(c, 0, ctx); return input.Where(n => !other.Any(o => ItemEqual(n, o) == true)).ToList(); }
            case "union": return Distinct(input.Concat(Arg(c, 0, ctx)));
            case "combine": return input.Concat(Arg(c, 0, ctx)).ToList();

            // Logic.
            case "not":
                var b = ToBool(input);
                return b == null ? [] : [Bool(!b.Value)];
            case "iif":
            {
                Args(c, 2, 3);
                var cond = ToBool(Eval(c.Args[0], input.Count > 0 ? input : ctx.This, ctx));
                return cond == true ? Eval(c.Args[1], ctx.This, ctx) : c.Args.Count > 2 ? Eval(c.Args[2], ctx.This, ctx) : [];
            }

            // Conversion.
            case "toString": return One(input, c.Name).Select(n => Node.Make(n.Text, "System.String")).ToList();
            case "toInteger":
                return One(input, c.Name).SelectMany(n => n.Value switch
                {
                    long l => [Node.Make(l, "System.Integer")],
                    bool x => [Node.Make(x ? 1L : 0L, "System.Integer")],
                    string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l2) => [Node.Make(l2, "System.Integer")],
                    _ => Array.Empty<Node>(),
                }).ToList();
            case "toDecimal":
                return One(input, c.Name).SelectMany(n => Number(n) is { } d ? [Node.Make(d, "System.Decimal")]
                    : n.Value is string s && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d2) ? [Node.Make(d2, "System.Decimal")] : Array.Empty<Node>()).ToList();
            case "toBoolean":
                return One(input, c.Name).SelectMany(n => n.Value switch
                {
                    bool x => [Bool(x)],
                    string s when s is "true" or "t" or "yes" or "y" or "1" or "1.0" => [Bool(true)],
                    string s when s is "false" or "f" or "no" or "n" or "0" or "0.0" => [Bool(false)],
                    long l when l is 0 or 1 => [Bool(l == 1)],
                    _ => Array.Empty<Node>(),
                }).ToList();
            case "toDate" or "toDateTime" or "toTime":
                return One(input, c.Name).Select(n => Node.Make(n.Text, "System." + c.Name[2..])).ToList();
            case "convertsToString": return [Bool(input.Count == 1 && input[0].Value != null)];
            case "convertsToInteger": return [Bool(Function(c with { Name = "toInteger" }, input, ctx).Count == 1)];
            case "convertsToDecimal": return [Bool(Function(c with { Name = "toDecimal" }, input, ctx).Count == 1)];
            case "convertsToBoolean": return [Bool(Function(c with { Name = "toBoolean" }, input, ctx).Count == 1)];

            // Strings.
            case "length": return One(input, c.Name).Select(n => Node.Make((long)Str(n).Length, "System.Integer")).ToList();
            case "upper": return One(input, c.Name).Select(n => Node.Make(Str(n).ToUpperInvariant(), "System.String")).ToList();
            case "lower": return One(input, c.Name).Select(n => Node.Make(Str(n).ToLowerInvariant(), "System.String")).ToList();
            case "trim": return One(input, c.Name).Select(n => Node.Make(Str(n).Trim(), "System.String")).ToList();
            case "toChars": return One(input, c.Name).SelectMany(n => Str(n).Select(ch => Node.Make(ch.ToString(), "System.String"))).ToList();
            case "startsWith" or "endsWith" or "contains" when input.Count <= 1:
            {
                if (input.Count == 0) return [];
                var s = Str(input[0]);
                var arg = StringArg(c, 0, ctx);
                if (arg == null) return [];
                return [Bool(c.Name switch
                {
                    "startsWith" => s.StartsWith(arg, StringComparison.Ordinal),
                    "endsWith" => s.EndsWith(arg, StringComparison.Ordinal),
                    _ => s.Contains(arg, StringComparison.Ordinal),
                })];
            }
            case "indexOf":
                return One(input, c.Name).Select(n => Node.Make((long)Str(n).IndexOf(StringArg(c, 0, ctx) ?? "", StringComparison.Ordinal), "System.Integer")).ToList();
            case "substring":
            {
                if (One(input, c.Name).Count == 0) return [];
                var s = Str(input[0]);
                var start = (int)(Number(Arg(c, 0, ctx).Single()) ?? 0);
                if (start < 0 || start >= s.Length) return [];
                var length = c.Args.Count > 1 ? (int)(Number(Arg(c, 1, ctx).Single()) ?? 0) : s.Length - start;
                return [Node.Make(s.Substring(start, Math.Clamp(length, 0, s.Length - start)), "System.String")];
            }
            case "replace":
                return One(input, c.Name).Select(n => Node.Make(Str(n).Replace(StringArg(c, 0, ctx) ?? "", StringArg(c, 1, ctx) ?? "", StringComparison.Ordinal), "System.String")).ToList();
            case "matches":
                return One(input, c.Name).Select(n => Bool(Regex.IsMatch(Str(n), StringArg(c, 0, ctx) ?? "", RegexOptions.Singleline, TimeSpan.FromSeconds(1)))).ToList();
            case "replaceMatches":
                return One(input, c.Name).Select(n => Node.Make(Regex.Replace(Str(n), StringArg(c, 0, ctx) ?? "", (StringArg(c, 1, ctx) ?? "").Replace("$", "$$", StringComparison.Ordinal), RegexOptions.None, TimeSpan.FromSeconds(1)), "System.String")).ToList();
            case "split": return One(input, c.Name).SelectMany(n => Str(n).Split(StringArg(c, 0, ctx) ?? ",").Select(p => Node.Make(p, "System.String"))).ToList();
            case "join": return [Node.Make(string.Join(StringArg(c, 0, ctx) ?? "", input.Select(n => n.Text)), "System.String")];

            // Maths.
            case "abs" or "ceiling" or "floor" or "round" or "truncate" or "sqrt" or "ln" or "exp":
                return One(input, c.Name).Select(n =>
                {
                    var x = Number(n) ?? throw new FhirPathException($"{c.Name}() needs a number.");
                    var integer = n.Value is long && c.Name is "abs";
                    decimal r = c.Name switch
                    {
                        "abs" => Math.Abs(x),
                        "ceiling" => Math.Ceiling(x),
                        "floor" => Math.Floor(x),
                        "round" => Math.Round(x, c.Args.Count > 0 ? (int)(Number(Arg(c, 0, ctx).Single()) ?? 0) : 0, MidpointRounding.AwayFromZero),
                        "truncate" => Math.Truncate(x),
                        "sqrt" => (decimal)Math.Sqrt((double)x),
                        "ln" => (decimal)Math.Log((double)x),
                        _ => (decimal)Math.Exp((double)x),
                    };
                    return Num(r, integer || c.Name is "ceiling" or "floor" or "truncate");
                }).ToList();

            // Tree navigation.
            case "children": return input.SelectMany(AllChildren).ToList();
            case "descendants":
            {
                var result = new List<Node>();
                var queue = new Queue<Node>(input.SelectMany(AllChildren));
                while (queue.Count > 0 && result.Count < 50000)
                {
                    var n = queue.Dequeue();
                    result.Add(n);
                    foreach (var x in AllChildren(n)) queue.Enqueue(x);
                }
                return result;
            }

            // Utility.
            case "trace": return input;
            case "today": return [Node.Make(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "System.Date")];
            case "now": return [Node.Make(DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture), "System.DateTime")];
            case "timeOfDay": return [Node.Make(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), "System.Time")];

            // FHIR's own.
            case "resolve": return input.SelectMany(n => Resolve(n)).ToList();
            case "extension":
            {
                var url = StringArg(c, 0, ctx);
                return input.SelectMany(n => Children(n, "extension")).Where(e => e.Json is JsonObject o && (string?)o["url"] == url).ToList();
            }
            case "memberOf":
            {
                var set = R4.ValueSet(StringArg(c, 0, ctx));
                if (set == null || input.Count == 0) return [];
                return [Bool(input.Any(n => Codes(n).Any(code => set.Any(s => s.Code == code.Code && (code.System == null || s.System == code.System)))))];
            }
            case "htmlChecks": return [Bool(true)];
            case "conformsTo": return [];
            case "hasTemplateIdOf": return [];
        }
        throw new FhirPathException($"{c.Name}() isn't a FHIRPath function this explorer knows.");
    }

    private static string TypeName(Expr e) => e switch
    {
        Member { Target: null } m => m.Name,
        Member { Target: Member { Target: null } ns } m => $"{ns.Name}.{m.Name}",
        Literal { Value: string s } => s,
        _ => throw new FhirPathException("Expected a type name."),
    };

    /// <summary>The codes an item holds: a code, a Coding, a CodeableConcept's codings.</summary>
    internal static IEnumerable<(string? System, string Code)> Codes(Node n)
    {
        switch (n.Json)
        {
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                yield return (null, v.ToString());
                break;
            case JsonObject o when o["coding"] is JsonArray codings:
                foreach (var cd in codings.OfType<JsonObject>())
                    if ((string?)cd["code"] is { } code) yield return ((string?)cd["system"], code);
                break;
            case JsonObject o when (string?)o["code"] is { } code:
                yield return ((string?)o["system"], code);
                break;
        }
        if (n.Literal is string s) yield return (null, s);
    }

    private IEnumerable<Node> Resolve(Node n)
    {
        var reference = n.Json is JsonObject o ? (string?)o["reference"] : n.Value as string;
        if (reference == null) yield break;
        if (reference.StartsWith('#') && n.Resource != null && FhirLibrary.Contained(n.Resource, reference[1..]) is { } contained)
        {
            yield return Node.Of(contained);
            yield break;
        }
        if (Library?.Resolve(reference, n.Resource) is { } hit) yield return Node.Of(hit.Resource);
    }
}
