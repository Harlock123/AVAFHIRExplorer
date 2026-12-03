using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AVAFHIRExplorer.Core.Fhir;

/// <summary>One FHIR resource: its type, id, its Bundle entry's fullUrl, and its JSON.</summary>
public sealed class FhirResource(int number, JsonObject json, string? fullUrl)
{
    /// <summary>Its position in the file, from 1 (a Bundle's entries in order; 1 for a single resource).</summary>
    public int Number { get; } = number;

    public JsonObject Json { get; } = json;

    public string? FullUrl { get; } = fullUrl;

    public string Type => (string?)Json["resourceType"] ?? "";

    public string? Id => Json["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>"Patient/123", or the type alone when it has no id.</summary>
    public string Reference => Id is { } id ? $"{Type}/{id}" : Type;

    /// <summary>A short label: the reference and what it is ("Observation/obs-1 Hemoglobin").</summary>
    public string Label => FhirDescriptions.Caption(this) is { Length: > 0 } c ? $"{Reference} {c}" : Reference;

    /// <summary>
    /// The patient this resource is about: its own id for a Patient, else the id its subject, patient or beneficiary
    /// reference names (the part after "Patient/").
    /// </summary>
    public string? PatientReference
    {
        get
        {
            if (Type == "Patient") return Reference;
            foreach (var key in new[] { "subject", "patient", "beneficiary" })
                if (Json[key] is JsonObject r && (string?)r["reference"] is { } reference)
                    return reference;
            return null;
        }
    }
}

/// <summary>How a FHIR file was written.</summary>
public enum FhirFormat { Json, Xml, Ndjson }

/// <summary>
/// A FHIR R4 file: a Bundle (its entries are the resources), a single resource, or bulk-data NDJSON (one resource a
/// line, read as a collection Bundle), in JSON or (read as JSON) XML. References within a Bundle resolve by fullUrl
/// or by "Type/id".
/// </summary>
public sealed class FhirDocument
{
    private FhirDocument(JsonObject root, IReadOnlyList<FhirResource> resources, FhirFormat format)
    {
        Root = root;
        Resources = resources;
        Format = format;
        (Text, Spans) = FhirText.Write(root);
    }

    public JsonObject Root { get; }

    public IReadOnlyList<FhirResource> Resources { get; }

    public FhirFormat Format { get; }

    public bool FromXml => Format == FhirFormat.Xml;

    public bool IsBundle => (string?)Root["resourceType"] == "Bundle";

    public string? BundleType => IsBundle ? (string?)Root["type"] : null;

    /// <summary>A searchset's total, when the server gave one.</summary>
    public int? Total => IsBundle && Root["total"] is JsonValue v && v.TryGetValue<int>(out var t) ? t : null;

    /// <summary>A Bundle's link with this relation ("next", "self"), or null.</summary>
    public string? Link(string relation) =>
        Root["link"] is JsonArray links ? links.OfType<JsonObject>().FirstOrDefault(l => (string?)l["relation"] == relation)?["url"]?.GetValue<string>() : null;

    /// <summary>The JSON, indented two spaces: what the raw view shows.</summary>
    public string Text { get; }

    /// <summary>Where each element is in <see cref="Text"/>, by its path from the root ("entry[0].resource.name[0].family").</summary>
    public IReadOnlyDictionary<string, (int Start, int Length)> Spans { get; }

    /// <summary>Whether the text looks like FHIR: JSON with a resourceType, or XML in the FHIR namespace.</summary>
    public static bool Looks(string text)
    {
        var t = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (t.StartsWith('{')) return t.Contains("\"resourceType\"", StringComparison.Ordinal);
        if (t.StartsWith('[')) return false;
        return t.StartsWith('<') && t.Contains("http://hl7.org/fhir", StringComparison.Ordinal);
    }

    public static FhirDocument Load(string path) => Parse(File.ReadAllText(path));

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Whether the text is NDJSON: more than one line, each a JSON object.</summary>
    public static bool IsNdjson(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 1 && lines.All(l => l.StartsWith('{') && l.EndsWith('}')) && lines[0].Contains("\"resourceType\"", StringComparison.Ordinal);
    }

    public static FhirDocument Parse(string text)
    {
        var t = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (t.StartsWith('<')) return FromRoot(FhirXml.ToJson(t), FhirFormat.Xml);
        if (IsNdjson(t))
        {
            var bundle = new JsonObject { ["resourceType"] = "Bundle", ["type"] = "collection", ["entry"] = new JsonArray() };
            var n = 0;
            foreach (var line in t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                n++;
                JsonObject r;
                try
                {
                    r = JsonNode.Parse(line, documentOptions: Lenient) as JsonObject ?? throw new FormatException($"Line {n} isn't a JSON object.");
                }
                catch (JsonException e)
                {
                    throw new FormatException($"Line {n} isn't valid JSON: {e.Message}", e);
                }
                if (r["resourceType"] is null) throw new FormatException($"Line {n} has no resourceType.");
                ((JsonArray)bundle["entry"]!).Add(new JsonObject { ["resource"] = r });
            }
            return FromRoot(bundle, FhirFormat.Ndjson);
        }
        JsonObject root;
        try
        {
            root = JsonNode.Parse(t, documentOptions: Lenient) as JsonObject
                ?? throw new FormatException("A FHIR file is a JSON object with a resourceType.");
        }
        catch (JsonException e)
        {
            throw new FormatException($"This isn't valid JSON: {e.Message}", e);
        }
        if (root["resourceType"] is null) throw new FormatException("There's no resourceType, so this isn't a FHIR resource or Bundle.");
        return FromRoot(root, FhirFormat.Json);
    }

    public static FhirDocument FromRoot(JsonObject root, FhirFormat format = FhirFormat.Json)
    {
        var resources = new List<FhirResource>();
        if ((string?)root["resourceType"] == "Bundle" && root["entry"] is JsonArray entries)
        {
            foreach (var e in entries)
                if (e?["resource"] is JsonObject r)
                    resources.Add(new FhirResource(resources.Count + 1, r, (string?)e["fullUrl"]));
        }
        else resources.Add(new FhirResource(1, root, null));
        return new FhirDocument(root, resources, format);
    }

    /// <summary>The resource a reference names (a fullUrl, "Type/id", or a full URL ending in Type/id), or null.</summary>
    public FhirResource? Resolve(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var r = reference.Trim();
        var byUrl = Resources.FirstOrDefault(x => x.FullUrl == r);
        if (byUrl != null) return byUrl;
        var parts = r.Split('/');
        if (parts.Length >= 2)
        {
            var (type, id) = (parts[^2], parts[^1]);
            if (parts.Length >= 4 && parts[^2] == "_history") (type, id) = (parts[^4], parts[^3]);
            return Resources.FirstOrDefault(x => x.Type == type && x.Id == id);
        }
        return null;
    }

    /// <summary>
    /// A resource by what a person or agent would write: its number from 1, "Patient/123", a fullUrl, or a type
    /// ("Patient": the first of it).
    /// </summary>
    public FhirResource Find(string which)
    {
        var w = which.Trim();
        if (int.TryParse(w, out var n))
            return n >= 1 && n <= Resources.Count ? Resources[n - 1] : throw new ArgumentException($"There are {Resources.Count} resources; {n} isn't one of them.");
        return Resolve(w) ?? Resources.FirstOrDefault(r => r.Type.Equals(w, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There's no resource \"{which}\". Give its number (from 1), \"Type/id\" or a type such as Patient.");
    }

    /// <summary>The path of a resource within the root: "entry[2].resource", or "" for a single resource.</summary>
    public string PathOf(FhirResource r) => IsBundle ? $"entry[{EntryIndex(r)}].resource" : "";

    private int EntryIndex(FhirResource r)
    {
        if (Root["entry"] is not JsonArray entries) return 0;
        for (var i = 0; i < entries.Count; i++)
            if (ReferenceEquals(entries[i]?["resource"], r.Json)) return i;
        return 0;
    }
}

/// <summary>Writes JSON indented, noting where each element's value starts and ends, so the raw view can highlight one.</summary>
internal static class FhirText
{
    public static (string Text, Dictionary<string, (int, int)> Spans) Write(JsonNode root)
    {
        var s = new StringBuilder();
        var spans = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        Node(root, "", 0);
        return (s.ToString(), spans);

        void Node(JsonNode? n, string path, int indent)
        {
            var start = s.Length;
            switch (n)
            {
                case JsonObject o:
                    s.Append('{');
                    var first = true;
                    foreach (var (k, v) in o)
                    {
                        s.Append(first ? "\n" : ",\n");
                        first = false;
                        s.Append(' ', indent + 2).Append(JsonSerializer.Serialize(k)).Append(": ");
                        Node(v, path.Length == 0 ? k : $"{path}.{k}", indent + 2);
                    }
                    if (!first) s.Append('\n').Append(' ', indent);
                    s.Append('}');
                    break;
                case JsonArray a:
                    s.Append('[');
                    for (var i = 0; i < a.Count; i++)
                    {
                        s.Append(i == 0 ? "\n" : ",\n").Append(' ', indent + 2);
                        Node(a[i], $"{path}[{i}]", indent + 2);
                    }
                    if (a.Count > 0) s.Append('\n').Append(' ', indent);
                    s.Append(']');
                    break;
                case null:
                    s.Append("null");
                    break;
                default:
                    s.Append(n.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                    break;
            }
            spans[path] = (start, s.Length - start);
        }
    }
}
