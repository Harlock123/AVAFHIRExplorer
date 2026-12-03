using System.Globalization;
using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.FhirPath;

namespace AVAFHIRExplorer.Core;

/// <summary>A search parameter as written: <c>name:modifier=value1,value2</c> (the values are alternatives).</summary>
public sealed record QueryParam(string Name, string? Modifier, IReadOnlyList<string> Values)
{
    public override string ToString() => $"{Name}{(Modifier != null ? ":" + Modifier : "")}={string.Join(",", Values)}";
}

/// <summary>
/// A search over the open files, written the way a FHIR server takes one: <c>Patient?family=smith&amp;birthdate=ge1970</c>,
/// <c>Observation?code=http://loinc.org|718-7&amp;_include=Observation:subject</c>, or just a type (<c>Condition</c>). Anything
/// else is a text search for the words anywhere in the resources.
/// </summary>
public sealed class FhirQuery
{
    public string? Type { get; private init; }

    public IReadOnlyList<QueryParam> Params { get; private init; } = [];

    /// <summary>For a text search: the words to find.</summary>
    public string? Text { get; private init; }

    public string Written { get; private init; } = "";

    public static readonly HashSet<string> Controls = ["_count", "_sort", "_include", "_revinclude", "_summary", "_elements", "_total", "_format", "_pretty"];

    public static FhirQuery Parse(string text)
    {
        var t = text.Trim();
        if (t.Length == 0) throw new ArgumentException("Type a search: Patient?name=smith, Observation?code=718-7, a type, or any text.");
        var q = t.IndexOf('?');
        var head = (q >= 0 ? t[..q] : t).Trim('/');
        if (R4.IsResource(head))
        {
            var ps = new List<QueryParam>();
            if (q >= 0)
                foreach (var part in t[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.IndexOf('=');
                    if (eq <= 0) throw new ArgumentException($"\"{part}\" isn't name=value.");
                    var name = Uri.UnescapeDataString(part[..eq]);
                    string? modifier = null;
                    var colon = name.IndexOf(':');
                    if (colon > 0) (name, modifier) = (name[..colon], name[(colon + 1)..]);
                    var values = part[(eq + 1)..].Split(',').Select(Uri.UnescapeDataString).ToList();
                    ps.Add(new QueryParam(name, modifier, values));
                }
            return new FhirQuery { Type = head, Params = ps, Written = t };
        }
        if (q >= 0 && head.Length > 0 && char.IsUpper(head[0]) && !head.Contains(' ', StringComparison.Ordinal))
            throw new ArgumentException($"\"{head}\" isn't a FHIR R4 resource type.");
        return new FhirQuery { Text = t, Written = t };
    }

    public override string ToString() => Written;
}

/// <summary>A search hit: a resource, why it matched (a value and where), and whether it came in through _include or _revinclude.</summary>
public sealed record SearchHit(Located Item, string Path, string Value, bool Included = false)
{
    public string File => Item.File.Path;
    public int Number => Item.Resource.Number;
}

public sealed record SearchResult(IReadOnlyList<SearchHit> Hits, bool More, IReadOnlyList<string> Notes)
{
    public int Matches => Hits.Count(h => !h.Included);
}

/// <summary>
/// FHIR search over the open files. Each parameter is the specification's own: its FHIRPath expression picks the
/// values, and its type decides how they match: token (<c>system|code</c>, <c>:not</c>, <c>:text</c>), string (starts
/// with, ignoring case and accents; <c>:exact</c>, <c>:contains</c>), date (with the prefixes eq, ne, lt, gt, le, ge,
/// sa, eb, ap, to the precision written), reference (<c>Patient/123</c> or an id; chained, <c>subject.name=smith</c>),
/// quantity, number and uri; <c>:missing</c> on any. Values separated by commas are alternatives; repeated parameters
/// must all match. <c>_include</c>, <c>_revinclude</c>, <c>_sort</c> and <c>_count</c> work too.
/// </summary>
public static class Search
{
    public static SearchResult Run(FhirLibrary library, FhirQuery q, int max = 1000) =>
        q.Text != null ? Text(library, q.Text, max) : Typed(library, new FhirPathEngine(library), q, max);

    public static SearchResult Run(IEnumerable<FhirFile> files, string query, int max = 1000) => Run(new FhirLibrary(files), FhirQuery.Parse(query), max);

    // ───────────────────────────── text ─────────────────────────────

    private static SearchResult Text(FhirLibrary library, string text, int max)
    {
        var hits = new List<SearchHit>();
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var item in library.All)
            foreach (var (path, value) in Values(item.Resource.Json, item.Resource.Type))
            {
                if (!words.All(w => value.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
                hits.Add(new SearchHit(item, path, value));
                if (hits.Count >= max) return new SearchResult(hits, true, []);
            }
        return new SearchResult(hits, false, []);
    }

    /// <summary>Every primitive value in a resource, with its path ("Patient.name[0].family").</summary>
    public static IEnumerable<(string Path, string Value)> Values(JsonNode? n, string path)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                    if (k != "resourceType")
                        foreach (var x in Values(v, path.Length == 0 ? k : $"{path}.{k}")) yield return x;
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    foreach (var x in Values(a[i], $"{path}[{i}]")) yield return x;
                break;
            case JsonValue v:
                yield return (path, v.ToString());
                break;
        }
    }

    // ───────────────────────────── typed ─────────────────────────────

    private static SearchResult Typed(FhirLibrary library, FhirPathEngine engine, FhirQuery q, int max)
    {
        var notes = new List<string>();
        var filters = new List<(QueryParam P, SearchParam Def, string[] Chain)>();
        var includes = new List<(string Type, string Param, bool Rev)>();
        int? count = null;
        string? sort = null;
        foreach (var p in q.Params)
        {
            if (FhirQuery.Controls.Contains(p.Name))
            {
                switch (p.Name)
                {
                    case "_count" when int.TryParse(p.Values[0], out var n): count = Math.Max(0, n); break;
                    case "_sort": sort = p.Values[0]; break;
                    case "_include" or "_revinclude":
                        foreach (var v in p.Values)
                        {
                            var parts = v.Split(':');
                            if (parts.Length < 2) throw new ArgumentException($"{p.Name}={v} should be Type:parameter (Observation:subject).");
                            includes.Add((parts[0], parts[1], p.Name == "_revinclude"));
                        }
                        break;
                    default: notes.Add($"{p.Name} is for servers; it's ignored here."); break;
                }
                continue;
            }
            var chain = p.Name.Split('.');
            var def = R4.SearchParam(q.Type!, chain[0]) ?? throw new ArgumentException($"{q.Type} has no search parameter \"{chain[0]}\". Its parameters include {string.Join(", ", R4.SearchParams(q.Type!).Select(x => x.Name).Take(24))}…");
            if (def.Type is "composite" or "special" && def.Name is not ("_text" or "_content"))
                throw new ArgumentException($"{def.Name} is a {def.Type} parameter, which only a server can search.");
            filters.Add((p, def, chain));
        }

        var matches = new List<(Located Item, string Path, string Value)>();
        foreach (var item in library.All)
        {
            if (!R4.Is(item.Resource.Type, q.Type!)) continue;
            var why = (Path: item.Resource.Type, Value: "");
            var ok = true;
            foreach (var (p, def, chain) in filters)
            {
                var m = Matches(engine, library, item.Resource, p, def, chain);
                if (m == null) { ok = false; break; }
                why = m.Value;
            }
            if (ok) matches.Add((item, why.Path, why.Value));
        }

        if (sort != null)
        {
            var desc = sort.StartsWith('-');
            var name = sort.TrimStart('-');
            var def = R4.SearchParam(q.Type!, name) ?? throw new ArgumentException($"_sort={sort}: {q.Type} has no search parameter \"{name}\".");
            string Key(Located l) => Safe(engine, l.Resource, def.Expression).FirstOrDefault() is { } n ? SortKey(n) : "";
            matches = (desc ? matches.OrderByDescending(m => Key(m.Item), StringComparer.Ordinal) : matches.OrderBy(m => Key(m.Item), StringComparer.Ordinal)).ToList();
        }

        var more = false;
        var limit = Math.Min(max, count ?? max);
        if (matches.Count > limit) { matches = matches.Take(limit).ToList(); more = true; }
        var hits = matches.Select(m => new SearchHit(m.Item, m.Path, m.Value)).ToList();

        // _include: what the matches refer to; _revinclude: what refers to them.
        foreach (var (type, param, rev) in includes)
        {
            var def = R4.SearchParam(type, param) ?? throw new ArgumentException($"{type} has no search parameter \"{param}\".");
            if (def.Type != "reference") throw new ArgumentException($"{type}:{param} isn't a reference parameter.");
            if (!rev)
            {
                foreach (var m in matches.Where(m => R4.Is(m.Item.Resource.Type, type)).ToList())
                    foreach (var n in Safe(engine, m.Item.Resource, def.Expression))
                        if (Reference(n) is { } r && library.Resolve(r, m.Item.Resource) is { } target && hits.All(h => h.Item.Resource != target.Resource))
                            hits.Add(new SearchHit(target, $"{type}:{param}", r, Included: true));
            }
            else
            {
                var found = matches.Select(m => m.Item.Resource).ToHashSet();
                foreach (var other in library.All.Where(l => R4.Is(l.Resource.Type, type)))
                    foreach (var n in Safe(engine, other.Resource, def.Expression))
                        if (Reference(n) is { } r && library.Resolve(r, other.Resource) is { } target && found.Contains(target.Resource) && hits.All(h => h.Item.Resource != other.Resource))
                            hits.Add(new SearchHit(other, $"{type}:{param}", r, Included: true));
            }
        }
        return new SearchResult(hits, more, notes);
    }

    private static List<Node> Safe(FhirPathEngine engine, FhirResource r, string expression)
    {
        if (expression.Length == 0) return [];
        try
        {
            return engine.Evaluate(r, expression);
        }
        catch (FhirPathException)
        {
            return [];
        }
    }

    private static string SortKey(Node n) => n.Json is JsonObject o
        ? (string?)o["family"] ?? (string?)o["start"] ?? o["value"]?.ToString() ?? (string?)o["code"] ?? n.Text
        : n.Text;

    /// <summary>Whether a resource matches a parameter; when it does, the value and where (for showing why).</summary>
    private static (string Path, string Value)? Matches(FhirPathEngine engine, FhirLibrary library, FhirResource r, QueryParam p, SearchParam def, string[] chain)
    {
        if (def.Name is "_text" or "_content")
        {
            var words = p.Values[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var found = Values(def.Name == "_text" ? r.Json["text"] : r.Json, r.Type).FirstOrDefault(v => words.All(w => v.Value.Contains(w, StringComparison.OrdinalIgnoreCase)));
            return found.Path != null ? found : null;
        }
        var values = Safe(engine, r, def.Expression);
        if (p.Modifier == "missing")
        {
            var missing = p.Values[0] == "true";
            return values.Count == 0 == missing ? (def.Name, missing ? "(missing)" : "(present)") : null;
        }
        if (chain.Length > 1)
        {
            // A chain: follow the reference, and search what it points to.
            foreach (var n in values)
            {
                if (Reference(n) is not { } reference || library.Resolve(reference, r) is not { } target) continue;
                if (p.Modifier != null && !R4.Is(target.Resource.Type, p.Modifier)) continue;
                var next = R4.SearchParam(target.Resource.Type, chain[1]);
                if (next == null) continue;
                var inner = Matches(engine, library, target.Resource, p with { Modifier = null }, next, chain[1..]);
                if (inner != null) return ($"{n.Path} → {inner.Value.Path}", inner.Value.Value);
            }
            return null;
        }
        var negate = p.Modifier == "not";
        foreach (var value in p.Values)
        {
            var hit = values.FirstOrDefault(n => Match(n, def, p.Modifier, value));
            if (negate)
            {
                if (hit != null) return null;
                continue;
            }
            if (hit != null) return (hit.Path, Show(hit));
        }
        return negate ? (def.Name, "(not " + string.Join(",", p.Values) + ")") : null;
    }

    /// <summary>A value as a search result shows it.</summary>
    public static string Show(Node n)
    {
        if (n.Value != null) return n.Text;
        if (n.Json is JsonObject o)
        {
            if ((string?)o["reference"] is { } r) return r;
            if (o["value"] is JsonValue qv && qv.GetValueKind() == System.Text.Json.JsonValueKind.Number) return $"{qv} {(string?)o["unit"] ?? (string?)o["code"]}".Trim();
            if (o["coding"] is JsonArray c && c.FirstOrDefault() is JsonObject first) return $"{(string?)first["system"]}|{(string?)first["code"]} {(string?)first["display"]}".Trim();
            if ((string?)o["code"] is { } code) return $"{(string?)o["system"]}|{code}";
            if (o["value"] is JsonValue v) return $"{v} {(string?)o["unit"]}".Trim();
            if ((string?)o["family"] is { } f) return $"{f}, {string.Join(" ", (o["given"] as JsonArray)?.Select(g => (string?)g) ?? [])}";
            if ((string?)o["start"] is { } s) return $"{s} – {(string?)o["end"]}";
        }
        return n.Json?.ToJsonString() ?? "";
    }

    /// <summary>A reference's text: a Reference's reference, or a canonical or uri's value.</summary>
    internal static string? Reference(Node n) => n.Json is JsonObject o ? (string?)o["reference"] : n.Value as string;

    private static bool Match(Node n, SearchParam def, string? modifier, string value) => def.Type switch
    {
        "token" => Token(n, modifier, value),
        "string" => Text(n, modifier, value),
        "date" => Date(n, value),
        "reference" => ReferenceMatch(n, modifier, value),
        "quantity" => QuantityMatch(n, value),
        "number" => NumberMatch(n, value),
        "uri" => modifier switch
        {
            "below" => n.Text.StartsWith(value, StringComparison.Ordinal),
            "above" => value.StartsWith(n.Text, StringComparison.Ordinal),
            _ => n.Text == value,
        },
        _ => false,
    };

    // ───────────────────────────── token ─────────────────────────────

    private static bool Token(Node n, string? modifier, string value)
    {
        if (modifier == "text")
        {
            var texts = new List<string?>();
            if (n.Json is JsonObject o)
            {
                texts.Add((string?)o["text"]);
                texts.Add((string?)o["display"]);
                if (o["coding"] is JsonArray c) texts.AddRange(c.OfType<JsonObject>().Select(x => (string?)x["display"]));
            }
            return texts.Any(t => t != null && Folded(t).StartsWith(Folded(value), StringComparison.Ordinal));
        }
        string? system = null;
        var code = value;
        var bar = value.IndexOf('|');
        if (bar >= 0) (system, code) = (value[..bar], value[(bar + 1)..]);
        foreach (var (s, c) in Tokens(n))
        {
            if (system is { Length: > 0 } && s != system) continue;
            if (system is { Length: 0 } && s != null) continue;
            if (code.Length == 0 || string.Equals(c, code, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>The system and code pairs a token search sees in an item.</summary>
    private static IEnumerable<(string? System, string Code)> Tokens(Node n)
    {
        if (n.Value != null)
        {
            yield return (null, n.Text);
            yield break;
        }
        if (n.Json is not JsonObject o) yield break;
        if (o["coding"] is JsonArray codings)
            foreach (var c in codings.OfType<JsonObject>())
                if ((string?)c["code"] is { } code) yield return ((string?)c["system"], code);
        if ((string?)o["code"] is { } own) yield return ((string?)o["system"], own);
        // An Identifier (system|value) or a ContactPoint (value).
        if (o["value"] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String) yield return ((string?)o["system"], value.ToString());
    }

    // ───────────────────────────── string ─────────────────────────────

    private static bool Text(Node n, string? modifier, string value)
    {
        var parts = new List<string>();
        if (n.Value != null) parts.Add(n.Text);
        else if (n.Json is JsonObject o)
            foreach (var (path, v) in Values(o, ""))
                if (!path.StartsWith("use", StringComparison.Ordinal) && !path.StartsWith("period", StringComparison.Ordinal) && !path.StartsWith("system", StringComparison.Ordinal) && !path.StartsWith("type", StringComparison.Ordinal))
                    parts.Add(v);
        var want = Folded(value);
        return parts.Any(p => modifier switch
        {
            "exact" => p == value,
            "contains" => Folded(p).Contains(want, StringComparison.Ordinal),
            _ => Folded(p).StartsWith(want, StringComparison.Ordinal),
        });
    }

    /// <summary>Text with case and accents removed, the way FHIR string searches compare.</summary>
    public static string Folded(string s)
    {
        var d = s.Normalize(System.Text.NormalizationForm.FormD);
        var b = new System.Text.StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) b.Append(char.ToLowerInvariant(c));
        return b.ToString();
    }

    // ───────────────────────────── dates ─────────────────────────────

    private static readonly string[] Prefixes = ["eq", "ne", "lt", "gt", "le", "ge", "sa", "eb", "ap"];

    private static (string Prefix, string Value) Prefix(string value) =>
        value.Length > 2 && Prefixes.Contains(value[..2]) ? (value[..2], value[2..]) : ("eq", value);

    private static bool Date(Node n, string value)
    {
        var (prefix, rest) = Prefix(value);
        var want = Range(rest) ?? throw new ArgumentException($"\"{rest}\" isn't a date (2024, 2024-03, 2024-03-15, 2024-03-15T10:00).");
        (DateTime Lo, DateTime Hi)? have = n.Json switch
        {
            JsonObject o when (string?)o["start"] is not null || (string?)o["end"] is not null =>
                (Range((string?)o["start"] ?? "0001")?.Lo ?? DateTime.MinValue, (string?)o["end"] is { } end ? Range(end)?.Hi ?? DateTime.MaxValue : DateTime.MaxValue),
            JsonValue => Range(n.Text),
            _ => null,
        };
        if (have is not { } h) return false;
        return prefix switch
        {
            "eq" => h.Lo >= want.Lo && h.Hi <= want.Hi,
            "ne" => !(h.Lo >= want.Lo && h.Hi <= want.Hi),
            "lt" => h.Lo < want.Lo,
            "gt" => h.Hi > want.Hi,
            "le" => h.Lo < want.Hi,
            "ge" => h.Hi > want.Lo,
            "sa" => h.Lo >= want.Hi,
            "eb" => h.Hi <= want.Lo,
            _ => h.Lo < want.Hi.AddDays(Math.Max(1, (want.Hi - want.Lo).TotalDays * 0.1)) && h.Hi > want.Lo.AddDays(-Math.Max(1, (want.Hi - want.Lo).TotalDays * 0.1)),
        };
    }

    /// <summary>The span of time a date covers at its precision: 2024 is the whole year, 2024-03-15T10:00 a minute.</summary>
    public static (DateTime Lo, DateTime Hi)? Range(string s)
    {
        var t = s.Trim();
        var inv = CultureInfo.InvariantCulture;
        switch (t.Length)
        {
            case 4 when int.TryParse(t, NumberStyles.None, inv, out var y) && y >= 1:
                var ys = new DateTime(Math.Min(y, 9999), 1, 1);
                return (ys, y >= 9999 ? DateTime.MaxValue : ys.AddYears(1));
            case 7 when DateTime.TryParseExact(t, "yyyy-MM", inv, DateTimeStyles.None, out var m):
                return (m, m.AddMonths(1));
            case 10 when DateTime.TryParseExact(t, "yyyy-MM-dd", inv, DateTimeStyles.None, out var d):
                return (d, d.AddDays(1));
        }
        if (DateTimeOffset.TryParse(t, inv, DateTimeStyles.AssumeUniversal, out var dto))
        {
            var lo = dto.UtcDateTime;
            var span = t.Count(c => c == ':') >= 2 ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1);
            return (lo, lo + span);
        }
        return null;
    }

    // ───────────────────────────── references, quantities, numbers ─────────────────────────────

    private static bool ReferenceMatch(Node n, string? modifier, string value)
    {
        if (modifier == "identifier")
            return n.Json is JsonObject io && io["identifier"] is JsonObject id && (string?)id["value"] is { } idv &&
                   (value.Contains('|', StringComparison.Ordinal) ? value == $"{(string?)id["system"]}|{idv}" : value == idv);
        if (Reference(n) is not { } r) return false;
        var want = value.TrimEnd('/');
        if (modifier != null && R4.IsResource(modifier) && !want.Contains('/', StringComparison.Ordinal)) want = $"{modifier}/{want}";
        if (r == want || r.EndsWith("/" + want, StringComparison.Ordinal)) return true;
        // Just an id: matches Type/id of any type.
        return !want.Contains('/', StringComparison.Ordinal) && r.Split('/') is { Length: >= 2 } parts && parts[^1] == want;
    }

    private static bool QuantityMatch(Node n, string value)
    {
        var (prefix, rest) = Prefix(value);
        var parts = rest.Split('|');
        if (!decimal.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) throw new ArgumentException($"\"{parts[0]}\" isn't a number.");
        if (n.Json is not JsonObject o || o["value"] is not JsonValue v || !v.TryGetValue<decimal>(out var have)) return false;
        if (parts.Length >= 3 && parts[2].Length > 0 && (string?)o["code"] != parts[2] && (string?)o["unit"] != parts[2]) return false;
        if (parts.Length >= 2 && parts[1].Length > 0 && (string?)o["system"] != parts[1]) return false;
        return Compare(prefix, have, number, parts[0]);
    }

    private static bool NumberMatch(Node n, string value)
    {
        var (prefix, rest) = Prefix(value);
        if (!decimal.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) throw new ArgumentException($"\"{rest}\" isn't a number.");
        return n.Value switch
        {
            long l => Compare(prefix, l, number, rest),
            decimal d => Compare(prefix, d, number, rest),
            _ => false,
        };
    }

    /// <summary>Compares a number with a search value to the precision it was written: 100 means 99.5 to 100.5.</summary>
    private static bool Compare(string prefix, decimal have, decimal want, string written)
    {
        var places = written.Contains('.', StringComparison.Ordinal) ? written.Length - written.IndexOf('.') - 1 : 0;
        var half = 0.5m / (decimal)Math.Pow(10, places);
        return prefix switch
        {
            "eq" => have >= want - half && have < want + half,
            "ne" => !(have >= want - half && have < want + half),
            "lt" or "eb" => have < want,
            "gt" or "sa" => have > want,
            "le" => have <= want,
            "ge" => have >= want,
            _ => Math.Abs(have - want) <= Math.Abs(want) * 0.1m,
        };
    }
}
