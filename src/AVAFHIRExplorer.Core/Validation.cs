using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.FhirPath;

namespace AVAFHIRExplorer.Core;

public enum Severity { Error, Warning, Information }

/// <summary>
/// A problem found in a resource: how bad, which resource (from 1; 0 for the file or Bundle as a whole), where (a
/// path such as <c>Patient.name[0].family</c>), what's wrong in words, and the kind of issue as an OperationOutcome
/// would name it (structure, required, value, code-invalid, invariant, not-found…).
/// </summary>
public sealed record Problem(Severity Severity, int Resource, string Location, string Text, string Code)
{
    public string SeverityName => Severity switch { Severity.Error => "error", Severity.Warning => "warning", _ => "information" };
}

/// <summary>
/// Checks resources against the FHIR R4 definitions: every element is one the resource or data type has; single
/// elements aren't arrays and repeating ones are; required elements are there; values are in their type's format
/// (dates, ids, codes, URIs, numbers, booleans); codes with a required binding come from its value set; references are
/// well formed, point to an allowed type, and resolve within the open files; nothing is empty; and the invariants the
/// specification writes in FHIRPath hold (pat-1, obs-6, per-1, ref-1…). Bundles are checked as Bundles too: unique
/// fullUrls, requests in transactions, a Composition first in a document.
/// </summary>
public static class Validator
{
    private const int MaxProblems = 2000;

    public static List<Problem> Check(FhirFile file, FhirLibrary? library = null)
    {
        var lib = library ?? FhirLibrary.Of(file);
        var problems = new List<Problem>();
        var doc = file.Document;
        if (doc.IsBundle && doc.Format != FhirFormat.Ndjson)
        {
            CheckResource(new FhirResource(0, doc.Root, null), lib, problems, 0, skipEntries: true);
            CheckBundle(doc, problems);
        }
        foreach (var r in doc.Resources)
        {
            CheckResource(r, lib, problems, r.Number, skipEntries: false);
            if (problems.Count > MaxProblems) break;
        }
        return problems.Take(MaxProblems).ToList();
    }

    /// <summary>The problems in one resource.</summary>
    public static List<Problem> Check(FhirResource r, FhirLibrary? library = null)
    {
        var problems = new List<Problem>();
        CheckResource(r, library, problems, r.Number, skipEntries: false);
        return problems;
    }

    private static void CheckResource(FhirResource r, FhirLibrary? lib, List<Problem> problems, int number, bool skipEntries)
    {
        var type = R4.Type(r.Type);
        if (type is not { IsResource: true })
        {
            problems.Add(new Problem(Severity.Error, number, r.Type, $"\"{r.Type}\" isn't a FHIR R4 resource type.", "structure"));
            return;
        }
        if (type.Abstract)
        {
            problems.Add(new Problem(Severity.Error, number, r.Type, $"{r.Type} is abstract: a resource can't be just a {r.Type}.", "structure"));
            return;
        }
        new Walk(r, lib, problems, number).Object(r.Json, new Position(type, type.Name), r.Type, isResource: true, skipEntries: skipEntries);
        if (r.Id is { } id && !Formats.Id.IsMatch(id))
            problems.Add(new Problem(Severity.Error, number, $"{r.Type}.id", $"\"{id}\" isn't a valid id (letters, digits, '-' and '.', up to 64).", "value"));
        if (!skipEntries) Invariants(r, lib, problems, number);
    }

    // ───────────────────────────── the walk ─────────────────────────────

    private sealed class Walk(FhirResource resource, FhirLibrary? lib, List<Problem> problems, int number)
    {
        private void Add(Severity s, string path, string text, string code)
        {
            if (problems.Count <= MaxProblems) problems.Add(new Problem(s, number, path, text, code));
        }

        public void Object(JsonObject o, Position at, string path, bool isResource = false, bool skipEntries = false)
        {
            if (o.Count == 0 || o.Count == 1 && isResource)
                Add(Severity.Error, path, "An element can't be empty: give it a value or leave it out.", "structure");
            foreach (var (key, value) in o)
            {
                if (key == "resourceType" && isResource) continue;
                if (key == "fhir_comments") continue;
                var name = key.StartsWith('_') ? key[1..] : key;
                var childPath = $"{path}.{key}";
                if (R4.Child(at, name) is not { } found)
                {
                    Add(Severity.Error, childPath, $"{at.Type.Name}{(at.Path != at.Type.Name ? " (" + at.Path + ")" : "")} has no element \"{name}\".", "structure");
                    continue;
                }
                var (def, type) = found;
                if (def.Max == "0")
                {
                    Add(Severity.Error, childPath, $"{def.Path} isn't allowed here (its cardinality is {def.Cardinality}).", "structure");
                    continue;
                }
                if (key.StartsWith('_'))
                {
                    // A primitive's id and extensions.
                    if (!R4.IsPrimitive(type)) Add(Severity.Error, childPath, $"\"_{name}\" is only for primitive elements; {def.Path} is a {type}.", "structure");
                    continue;
                }
                if (skipEntries && key == "entry") continue;
                if (def.IsArray)
                {
                    if (value is not JsonArray a)
                    {
                        Add(Severity.Error, childPath, $"{def.Path} repeats ({def.Cardinality}), so in JSON it's an array, even with one item.", "structure");
                        Value(value, def, type, at, childPath);
                        continue;
                    }
                    if (a.Count == 0) Add(Severity.Error, childPath, "An array can't be empty: leave the element out instead.", "structure");
                    for (var i = 0; i < a.Count; i++) Value(a[i], def, type, at, $"{childPath}[{i}]");
                }
                else
                {
                    if (value is JsonArray)
                    {
                        Add(Severity.Error, childPath, $"{def.Path} can only have one value ({def.Cardinality}), but it's an array.", "structure");
                        continue;
                    }
                    Value(value, def, type, at, childPath);
                }
            }
            // Required elements.
            foreach (var def in at.Type.ChildrenOf(at.Path))
            {
                if (def.Min < 1) continue;
                var present = def.IsChoice
                    ? def.TypeCodes.Any(t => o.ContainsKey(def.BaseName + char.ToUpperInvariant(t[0]) + t[1..]))
                    : o.ContainsKey(def.Name) || o.ContainsKey("_" + def.Name);
                if (!present)
                    Add(Severity.Error, $"{path}.{def.Name}", $"{def.Path} is required ({def.Cardinality}): {def.Short}.", "required");
            }
        }

        private void Value(JsonNode? v, ElementDef def, string type, Position at, string path)
        {
            if (v == null)
            {
                Add(Severity.Error, path, "null isn't a FHIR value: leave the element out.", "structure");
                return;
            }
            if (type == "Resource" || R4.IsResource(type))
            {
                if (v is not JsonObject inner || (string?)inner["resourceType"] is not { } rt)
                    Add(Severity.Error, path, $"{def.Path} holds a resource: an object with a resourceType.", "structure");
                else if (def.Path is "Bundle.entry.resource")
                {
                    // Checked as resources in their own right.
                }
                else if (R4.Type(rt) is { IsResource: true } t)
                    new Walk(new FhirResource(0, inner, null), lib, problems, number).Object(inner, new Position(t, t.Name), path, isResource: true);
                else Add(Severity.Error, path, $"\"{rt}\" isn't a FHIR R4 resource type.", "structure");
                return;
            }
            if (R4.IsPrimitive(type))
            {
                Primitive(v, def, type, path);
                return;
            }
            if (v is not JsonObject o)
            {
                Add(Severity.Error, path, $"{def.Path} is a {type}, which is an object in JSON, not {Kind(v)}.", "structure");
                return;
            }
            if (R4.Into(at, def, type) is { } into) Object(o, into, path);
            if (type is "Coding" or "CodeableConcept" && def.Binding != null) Binding(o, def, type, path);
            if (type == "Reference") Reference(o, def, path);
        }

        private static string Kind(JsonNode v) => v switch
        {
            JsonArray => "an array",
            JsonObject => "an object",
            JsonValue x => x.GetValueKind() switch
            {
                JsonValueKind.String => "text",
                JsonValueKind.Number => "a number",
                JsonValueKind.True or JsonValueKind.False => "true or false",
                _ => "a value",
            },
            _ => "a value",
        };

        private void Primitive(JsonNode v, ElementDef def, string type, string path)
        {
            if (v is not JsonValue jv)
            {
                Add(Severity.Error, path, $"{def.Path} is a {type}, a single value, not {Kind(v)}.", "structure");
                return;
            }
            var kind = jv.GetValueKind();
            var want = type switch
            {
                "boolean" or "System.Boolean" => JsonValueKind.True,
                "integer" or "positiveInt" or "unsignedInt" or "decimal" or "System.Integer" or "System.Decimal" => JsonValueKind.Number,
                _ => JsonValueKind.String,
            };
            if (want == JsonValueKind.True ? kind is not (JsonValueKind.True or JsonValueKind.False) : kind != want)
            {
                Add(Severity.Error, path, $"{def.Path} is a {type}, so in JSON it's {(want == JsonValueKind.True ? "true or false" : want == JsonValueKind.Number ? "a number (no quotes)" : "a string (in quotes)")}, not {Kind(v)}.", "value");
                return;
            }
            var text = jv.ToString();
            if (want == JsonValueKind.String && text.Length == 0)
            {
                Add(Severity.Error, path, "An empty string isn't a value: leave the element out.", "value");
                return;
            }
            var (ok, what) = Formats.Check(type, jv);
            if (!ok) Add(Severity.Error, path, $"\"{(text.Length > 80 ? text[..80] + "…" : text)}\" isn't a valid {type}: {what}.", "value");
            if (type == "code" && def.Binding != null && R4.ValueSet(def.Binding) is { } set && set.All(c => c.Code != text))
                Add(Severity.Error, path, $"\"{text}\" isn't one of {def.Path}'s codes ({string.Join(", ", set.Take(12).Select(c => c.Code))}{(set.Count > 12 ? "…" : "")}).", "code-invalid");
        }

        private void Binding(JsonObject o, ElementDef def, string type, string path)
        {
            if (R4.ValueSet(def.Binding) is not { } set) return;
            var codings = type == "Coding" ? [o] : (o["coding"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (codings.Count == 0) return;
            var systems = set.Select(c => c.System).Distinct().ToList();
            var relevant = codings.Where(c => (string?)c["system"] is not { } s || systems.Contains(s)).ToList();
            if (relevant.Count == 0)
            {
                Add(Severity.Error, path, $"{def.Path} must have a code from {def.Binding} (from {string.Join(" or ", systems)}).", "code-invalid");
                return;
            }
            foreach (var c in relevant)
                if ((string?)c["code"] is { } code && set.All(x => x.Code != code))
                    Add(Severity.Error, path, $"\"{code}\" isn't in {def.Binding} ({string.Join(", ", set.Take(12).Select(x => x.Code))}{(set.Count > 12 ? "…" : "")}).", "code-invalid");
        }

        private void Reference(JsonObject o, ElementDef def, string path)
        {
            if ((string?)o["reference"] is not { } reference) return;
            var targets = def.Targets("Reference");
            string? typeNamed = null;
            if (reference.StartsWith('#'))
            {
                if (reference.Length > 1 && FhirLibrary.Contained(resource, reference[1..]) is null)
                    Add(Severity.Error, path, $"There's no contained resource \"{reference}\".", "not-found");
                return;
            }
            if (reference.StartsWith("urn:uuid:", StringComparison.Ordinal))
            {
                if (!Formats.Uuid.IsMatch(reference)) Add(Severity.Error, path, $"\"{reference}\" isn't a valid urn:uuid.", "value");
            }
            else if (reference.StartsWith("urn:", StringComparison.Ordinal) || reference.Contains("://", StringComparison.Ordinal))
            {
                var parts = reference.Split('?')[0].Split('/');
                if (parts.Length >= 2 && R4.IsResource(parts[^2])) typeNamed = parts[^2];
                else if (parts.Length >= 4 && parts[^2] == "_history" && R4.IsResource(parts[^4])) typeNamed = parts[^4];
            }
            else
            {
                var parts = reference.Split('/');
                if (parts.Length is 2 or 4 && R4.IsResource(parts[0]) && Formats.Id.IsMatch(parts[1])) typeNamed = parts[0];
                else
                {
                    Add(Severity.Error, path, $"\"{reference}\" isn't a reference FHIR can follow: write Type/id, a full URL, urn:uuid:…, or #id for a contained resource.", "value");
                    return;
                }
            }
            var resolved = lib?.Resolve(reference, resource);
            var actual = resolved?.Resource.Type ?? typeNamed;
            if (actual != null && targets.Count > 0 && !targets.Any(t => R4.Is(actual, t)))
                Add(Severity.Error, path, $"{def.Path} can refer to {string.Join(", ", targets)}, not a {actual}.", "structure");
            if ((string?)o["type"] is { } declared && actual != null && declared != actual)
                Add(Severity.Error, path, $"The reference's type says {declared}, but it refers to a {actual}.", "value");
            if (resolved == null && lib != null && !reference.Contains("://", StringComparison.Ordinal))
                Add(Severity.Warning, path, $"\"{reference}\" isn't in the open files.", "not-found");
        }
    }

    // ───────────────────────────── bundles ─────────────────────────────

    private static void CheckBundle(FhirDocument doc, List<Problem> problems)
    {
        if (doc.Root["entry"] is not JsonArray entries) return;
        var type = doc.BundleType;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not JsonObject e) continue;
            var where = $"Bundle.entry[{i}]";
            var fullUrl = (string?)e["fullUrl"];
            var r = e["resource"] as JsonObject;
            if (fullUrl != null)
            {
                var key = fullUrl + "|" + (string?)r?["meta"]?["versionId"];
                if (seen.TryGetValue(key, out var first) && type != "history")
                    problems.Add(new Problem(Severity.Error, 0, where + ".fullUrl", $"fullUrl {fullUrl} is used by entry {first} too: each entry's must be different.", "invariant"));
                seen.TryAdd(key, i);
                if (!fullUrl.Contains(':', StringComparison.Ordinal))
                    problems.Add(new Problem(Severity.Error, 0, where + ".fullUrl", $"fullUrl \"{fullUrl}\" must be absolute (http…, urn:uuid:…).", "value"));
                else if (r != null && (string?)r["id"] is { } id && fullUrl.Contains("://", StringComparison.Ordinal) && !fullUrl.Split('/').TakeLast(3).Contains(id))
                    problems.Add(new Problem(Severity.Warning, 0, where + ".fullUrl", $"fullUrl {fullUrl} doesn't end with the resource's id ({id}).", "value"));
            }
            if (type is "transaction" or "batch" && e["request"] is null)
                problems.Add(new Problem(Severity.Error, 0, where, $"A {type} entry needs a request (method and url).", "required"));
            if (type is "searchset" && e["search"] is null)
                problems.Add(new Problem(Severity.Information, 0, where, "A searchset entry usually says how it matched (search.mode).", "informational"));
            if (r == null && type is not ("transaction" or "batch" or "transaction-response" or "batch-response" or "history"))
                problems.Add(new Problem(Severity.Error, 0, where, "This entry has no resource.", "required"));
        }
        if (type == "document" && doc.Resources.FirstOrDefault()?.Type != "Composition")
            problems.Add(new Problem(Severity.Error, 0, "Bundle.entry[0]", "A document Bundle starts with its Composition.", "invariant"));
        if (type == "message" && doc.Resources.FirstOrDefault()?.Type != "MessageHeader")
            problems.Add(new Problem(Severity.Error, 0, "Bundle.entry[0]", "A message Bundle starts with its MessageHeader.", "invariant"));
    }

    // ───────────────────────────── invariants ─────────────────────────────

    /// <summary>The specification's invariants for a resource: its own and its bases', its elements', and its data types' wherever they're used.</summary>
    private static void Invariants(FhirResource r, FhirLibrary? lib, List<Problem> problems, int number)
    {
        var type = R4.Type(r.Type)!;
        var engine = new FhirPathEngine(lib);
        var root = Node.Of(r);
        foreach (var rule in type.Rules.Concat(R4.Bases(type).SelectMany(b => b.Rules)))
            Apply(engine, rule, [root], root, problems, number);
        foreach (var e in type.Elements)
        {
            if (e.Rules.Count == 0 || e.Path.Contains("[x]", StringComparison.Ordinal)) continue;
            List<Node> nodes;
            try
            {
                nodes = engine.Evaluate(root, FhirPathEngine.Compile(e.Path), root);
            }
            catch (FhirPathException)
            {
                continue;
            }
            foreach (var rule in e.Rules) Apply(engine, rule, nodes, root, problems, number);
        }
        // Data types' own rules (Period's start before end, Reference's ref-1…), wherever the type is used.
        var typed = new Dictionary<string, List<Node>>(StringComparer.Ordinal);
        foreach (var n in Descendants(engine, root))
        {
            if (n.Type.Length == 0 || R4.Type(n.Type) is not { Kind: "complex-type", Rules.Count: > 0 }) continue;
            if (!typed.TryGetValue(n.Type, out var list)) typed[n.Type] = list = [];
            list.Add(n);
        }
        foreach (var (t, nodes) in typed)
            foreach (var rule in R4.Type(t)!.Rules) Apply(engine, rule, nodes, root, problems, number);
    }

    private static List<Node> Descendants(FhirPathEngine engine, Node root)
    {
        try
        {
            return engine.Evaluate(root, FhirPathEngine.Compile("descendants()"), root);
        }
        catch (FhirPathException)
        {
            return [];
        }
    }

    private static void Apply(FhirPathEngine engine, Rule rule, IEnumerable<Node> nodes, Node root, List<Problem> problems, int number)
    {
        Expr expr;
        try
        {
            expr = FhirPathEngine.Compile(rule.Expression);
        }
        catch (FhirPathException)
        {
            return;
        }
        foreach (var n in nodes)
        {
            bool? ok;
            try
            {
                ok = FhirPathEngine.ToBool(engine.Evaluate(n, expr, root));
            }
            catch (Exception e) when (e is FhirPathException or InvalidOperationException or FormatException or ArgumentException)
            {
                continue;
            }
            if (ok == false && problems.Count <= MaxProblems)
                problems.Add(new Problem(rule.Severity == "warning" ? Severity.Warning : Severity.Error, number, n.Path, $"{rule.Key}: {rule.Human}", "invariant"));
        }
    }
}

/// <summary>The formats of FHIR R4's primitive types, as the specification gives them.</summary>
public static class Formats
{
    private const string DatePattern = "([0-9]([0-9]([0-9][1-9]|[1-9]0)|[1-9]00)|[1-9]000)(-(0[1-9]|1[0-2])(-(0[1-9]|[1-2][0-9]|3[0-1]))?)?";
    private const string TimePattern = "([01][0-9]|2[0-3]):[0-5][0-9]:([0-5][0-9]|60)(\\.[0-9]+)?";
    private const string ZonePattern = "(Z|(\\+|-)((0[0-9]|1[0-3]):[0-5][0-9]|14:00))";

    public static readonly Regex Id = new(@"^[A-Za-z0-9\-\.]{1,64}$", RegexOptions.CultureInvariant);
    public static readonly Regex Uuid = new(@"^urn:uuid:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant);
    private static readonly Regex Oid = new(@"^urn:oid:[0-2](\.(0|[1-9][0-9]*))+$", RegexOptions.CultureInvariant);
    private static readonly Regex Code = new(@"^[^\s]+( [^\s]+)*$", RegexOptions.CultureInvariant);
    private static readonly Regex Date = new($"^{DatePattern}$", RegexOptions.CultureInvariant);
    private static readonly Regex DateTime = new($"^{DatePattern}(T{TimePattern}{ZonePattern})?$", RegexOptions.CultureInvariant);
    private static readonly Regex Instant = new($"^([0-9]{{4}})-(0[1-9]|1[0-2])-(0[1-9]|[1-2][0-9]|3[0-1])T{TimePattern}{ZonePattern}$", RegexOptions.CultureInvariant);
    private static readonly Regex Time = new($"^{TimePattern}$", RegexOptions.CultureInvariant);
    private static readonly Regex Uri = new(@"^\S*$", RegexOptions.CultureInvariant);
    private static readonly Regex Base64 = new(@"^(\s*([0-9a-zA-Z\+/=]){4}\s*)+$", RegexOptions.CultureInvariant);

    /// <summary>Whether a value is in its type's format, and if not, what the format is.</summary>
    public static (bool Ok, string Want) Check(string type, JsonValue v)
    {
        var s = v.ToString();
        switch (type)
        {
            case "integer":
                return v.TryGetValue<int>(out _) ? (true, "") : (false, "a whole number (32-bit)");
            case "positiveInt":
                return v.TryGetValue<int>(out var p) && p >= 1 ? (true, "") : (false, "a whole number from 1");
            case "unsignedInt":
                return v.TryGetValue<int>(out var u) && u >= 0 ? (true, "") : (false, "a whole number from 0");
            case "id":
                return Id.IsMatch(s) ? (true, "") : (false, "letters, digits, '-' and '.', up to 64");
            case "code":
                return Code.IsMatch(s) ? (true, "") : (false, "no space at either end, and single spaces inside");
            case "date":
                return Date.IsMatch(s) && Real(s) ? (true, "") : (false, "YYYY, YYYY-MM or YYYY-MM-DD, a day there is");
            case "dateTime":
                return DateTime.IsMatch(s) && Real(s) ? (true, "") : (false, "YYYY, YYYY-MM, YYYY-MM-DD, or YYYY-MM-DDThh:mm:ss with a time zone (Z or +hh:mm)");
            case "instant":
                return Instant.IsMatch(s) && Real(s) ? (true, "") : (false, "YYYY-MM-DDThh:mm:ss with a time zone");
            case "time":
                return Time.IsMatch(s) ? (true, "") : (false, "hh:mm:ss");
            case "uri" or "url" or "canonical":
                return Uri.IsMatch(s) ? (true, "") : (false, "no spaces");
            case "oid":
                return Oid.IsMatch(s) ? (true, "") : (false, "urn:oid: and dotted numbers");
            case "uuid":
                return Uuid.IsMatch(s) ? (true, "") : (false, "urn:uuid: and a UUID");
            case "base64Binary":
                return Base64.IsMatch(s) ? (true, "") : (false, "base64 text");
            case "xhtml":
                return s.TrimStart().StartsWith("<div", StringComparison.Ordinal) ? (true, "") : (false, "XHTML inside a <div>");
        }
        return (true, "");
    }

    /// <summary>Whether a date-time names a real day (no 31 February).</summary>
    private static bool Real(string s) =>
        s.Length < 10 || System.DateTime.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
