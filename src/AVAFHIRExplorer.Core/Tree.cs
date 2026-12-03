using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core;

/// <summary>
/// One node of a resource's tree: an element with its path, value, the definition shown beside it (type, cardinality,
/// description, what a code means, what a reference points to), and where it is in the raw text.
/// </summary>
public sealed class TreeNode
{
    public required string Label { get; init; }

    /// <summary>The node's path: "Patient/p1:name[0].family".</summary>
    public required string Path { get; init; }

    public string? Value { get; init; }

    /// <summary>The definition in a line: "HumanName 0..*: A name associated with the patient".</summary>
    public string? Definition { get; init; }

    /// <summary>The short form beside the node: "HumanName 0..*", or a code's meaning.</summary>
    public string? Brief { get; init; }

    /// <summary>The resource a reference points to, when it's open.</summary>
    public Located? Target { get; init; }

    /// <summary>Where it is in the file's raw text; -1 when it isn't there.</summary>
    public int Start { get; init; } = -1;

    public int Length { get; init; }

    public List<TreeNode> Children { get; } = [];

    /// <summary>Every node under this one, this one first.</summary>
    public IEnumerable<TreeNode> Flatten()
    {
        yield return this;
        foreach (var c in Children)
            foreach (var n in c.Flatten()) yield return n;
    }

    public override string ToString() => Value is { Length: > 0 } v ? $"{Label} = {v}" : Label;
}

/// <summary>Builds a resource's tree: its elements with their R4 definitions, codes' meanings, and references resolved among the open files.</summary>
public static class FhirTree
{
    public static List<TreeNode> Build(FhirDocument doc, FhirLibrary? library = null) => doc.Resources.Select(r => Resource(doc, r, library)).ToList();

    public static TreeNode Resource(FhirDocument doc, FhirResource r, FhirLibrary? library = null)
    {
        var basePath = doc.PathOf(r);
        var (start, length) = doc.Spans.TryGetValue(basePath, out var span) ? span : (-1, 0);
        var node = new TreeNode
        {
            Label = $"{r.Number}. {r.Label}",
            Path = r.Reference,
            Definition = FhirDescriptions.Resource(r.Type),
            Brief = r.Type,
            Start = start,
            Length = length,
        };
        var at = R4.Root(r.Type);
        foreach (var (k, v) in r.Json)
            if (k != "resourceType") Add(node, doc, r, library, at, k, v, k, basePath.Length == 0 ? k : $"{basePath}.{k}");
        return node;
    }

    private static void Add(TreeNode parent, FhirDocument doc, FhirResource r, FhirLibrary? library, Position? at, string key, JsonNode? v, string path, string textPath)
    {
        var name = key.StartsWith('_') ? key[1..] : key;
        var found = at is { } a ? R4.Child(a, name) : null;
        if (found is { Type: "System.String" } fs) found = (fs.Element, name == "id" ? "id" : name == "url" ? "uri" : "string");
        var into = found is { } f && at is { } a2 ? R4.Into(a2, f.Element, f.Type) : null;
        if (v is JsonObject inner && (string?)inner["resourceType"] is { } rt) into = R4.Root(rt);
        if (v is JsonArray arr)
        {
            var (s0, l0) = doc.Spans.TryGetValue(textPath, out var sp) ? sp : (-1, 0);
            var list = new TreeNode
            {
                Label = $"{key} ({arr.Count})",
                Path = $"{r.Reference}:{path}",
                Definition = Describe(found, null),
                Brief = found is { } ff ? $"{ff.Type} {ff.Element.Cardinality}" : null,
                Start = s0,
                Length = l0,
            };
            for (var i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                var itemInto = item is JsonObject io && (string?)io["resourceType"] is { } irt ? R4.Root(irt) : into;
                list.Children.Add(Element(doc, r, library, found, itemInto, $"[{i}]", item, $"{path}[{i}]", $"{textPath}[{i}]"));
            }
            parent.Children.Add(list);
            return;
        }
        parent.Children.Add(Element(doc, r, library, found, into, key, v, path, textPath));
    }

    private static TreeNode Element(FhirDocument doc, FhirResource r, FhirLibrary? library, (ElementDef Element, string Type)? found, Position? into, string label, JsonNode? v, string path, string textPath)
    {
        var (start, length) = doc.Spans.TryGetValue(textPath, out var span) ? span : (-1, 0);
        string? value = v is JsonValue jv ? jv.ToString() : null;
        Located? target = null;
        FhirResource? points = null;
        var meaning = value != null && found is { } f0 && f0.Element.Binding != null ? R4.Display(f0.Element.Binding, value) : null;
        if (v is JsonObject o)
        {
            if ((string?)o["reference"] is { } reference)
            {
                target = library?.Resolve(reference, r);
                points = target?.Resource ?? doc.Resolve(reference);
                value = reference;
            }
            else if ((string?)o["code"] is { } code && (string?)o["system"] is { } system && o["display"] is null)
                meaning = R4.CodeDisplay(system, code);
        }
        var description = Describe(found, meaning);
        if (points != null) description = (description != null ? description + ". " : "") + $"Refers to {points.Label}";
        var node = new TreeNode
        {
            Label = label,
            Path = $"{r.Reference}:{path}",
            Value = value,
            Definition = description,
            Brief = meaning ?? (found is { } f ? $"{f.Type} {f.Element.Cardinality}" : null),
            Target = target,
            Start = start,
            Length = length,
        };
        if (v is JsonObject obj && (string?)obj["resourceType"] is null)
            foreach (var (k, child) in obj) Add(node, doc, r, library, into, k, child, $"{path}.{k}", $"{textPath}.{k}");
        else if (v is JsonObject res)
            foreach (var (k, child) in res)
                if (k != "resourceType") Add(node, doc, r, library, into, k, child, $"{path}.{k}", $"{textPath}.{k}");
        return node;
    }

    /// <summary>An element's definition in a line: "HumanName 0..*: A name associated with the patient. female = Female".</summary>
    public static string? Describe((ElementDef Element, string Type)? found, string? meaning)
    {
        if (found is not { } f) return meaning;
        var text = $"{f.Element.Path}  {f.Type} {f.Element.Cardinality}: {f.Element.Short}";
        if (f.Element.Binding != null) text += $" (codes from {f.Element.Binding.Replace("http://hl7.org/fhir/ValueSet/", "", StringComparison.Ordinal)})";
        if (meaning != null) text += $". Means: {meaning}";
        return text;
    }

    /// <summary>The element at <paramref name="path"/> in a resource ("name[0].family"), or null.</summary>
    public static JsonNode? Select(FhirResource r, string path)
    {
        JsonNode? n = r.Json;
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part;
            var indexes = new List<int>();
            var b = part.IndexOf('[');
            if (b >= 0)
            {
                name = part[..b];
                foreach (var idx in part[b..].Split(['[', ']'], StringSplitOptions.RemoveEmptyEntries))
                    indexes.Add(int.Parse(idx, System.Globalization.CultureInfo.InvariantCulture));
            }
            n = n is JsonObject o ? o[name] : null;
            foreach (var i in indexes) n = n is JsonArray a && i >= 0 && i < a.Count ? a[i] : null;
            if (n == null) return null;
        }
        return n;
    }
}
