using System.IO.Compression;
using System.Text.Json;

namespace AVAFHIRExplorer.Core.Definitions;

/// <summary>An invariant: a rule a resource or element must meet, written in FHIRPath.</summary>
public sealed record Rule(string Key, string Severity, string Human, string Expression);

/// <summary>
/// One element of a resource or data type, as FHIR R4 defines it: its path ("Patient.name", "Observation.value[x]"),
/// how many it may have, its types (a reference's with its target resources: "Reference(Patient|Group)"), a short
/// description, the value set its codes must come from when the binding is required, and its invariants.
/// </summary>
public sealed record ElementDef(string Path, int Min, string Max, IReadOnlyList<string> Types, string Short, string? Binding, IReadOnlyList<Rule> Rules)
{
    /// <summary>Its name, the last part of the path ("value[x]").</summary>
    public string Name => Path[(Path.LastIndexOf('.') + 1)..];

    public bool IsArray => Max != "0" && Max != "1";

    public bool IsChoice => Path.EndsWith("[x]", StringComparison.Ordinal);

    /// <summary>The name without "[x]".</summary>
    public string BaseName => IsChoice ? Name[..^3] : Name;

    /// <summary>The cardinality as FHIR writes it: "0..1", "1..*".</summary>
    public string Cardinality => $"{Min}..{Max}";

    /// <summary>The type codes alone ("Reference", "HumanName", "string").</summary>
    public IEnumerable<string> TypeCodes => Types.Select(TypeCode);

    /// <summary>The resources a reference may point to (empty when it may be any).</summary>
    public IReadOnlyList<string> Targets(string type)
    {
        var t = Types.FirstOrDefault(x => TypeCode(x) == type);
        if (t == null) return [];
        var open = t.IndexOf('(');
        if (open < 0) return [];
        var list = t[(open + 1)..^1].Split('|', StringSplitOptions.RemoveEmptyEntries);
        return list.Contains("Resource") ? [] : list;
    }

    public static string TypeCode(string t) => t.IndexOf('(') is var i and >= 0 ? t[..i] : t;

    /// <summary>The types in words: "HumanName", "Reference(Patient | Group)", "Quantity | string | …".</summary>
    public string TypeText => string.Join(" | ", Types.Select(t => t.StartsWith('@') ? t[1..] : t.Replace("|", " | ", StringComparison.Ordinal)));
}

/// <summary>A resource, data type or primitive type of FHIR R4, with its elements.</summary>
public sealed class TypeDef
{
    internal TypeDef(string name, string kind, string? baseName, bool isAbstract, string description, List<ElementDef> elements, List<Rule> rules)
    {
        Name = name;
        Kind = kind;
        Base = baseName;
        Abstract = isAbstract;
        Description = description;
        Elements = elements;
        Rules = rules;
        ByPath = elements.ToDictionary(e => e.Path, StringComparer.Ordinal);
    }

    public string Name { get; }

    /// <summary>"resource", "complex-type" or "primitive-type".</summary>
    public string Kind { get; }

    public string? Base { get; }

    public bool Abstract { get; }

    public string Description { get; }

    public IReadOnlyList<ElementDef> Elements { get; }

    /// <summary>The invariants on the type itself.</summary>
    public IReadOnlyList<Rule> Rules { get; }

    public IReadOnlyDictionary<string, ElementDef> ByPath { get; }

    public bool IsResource => Kind == "resource";

    public bool IsPrimitive => Kind == "primitive-type";

    /// <summary>The elements directly under a path ("Patient.contact" gives contact's own elements).</summary>
    public IEnumerable<ElementDef> ChildrenOf(string path) =>
        Elements.Where(e => e.Path.Length > path.Length + 1 && e.Path.StartsWith(path, StringComparison.Ordinal) && e.Path[path.Length] == '.' && e.Path.IndexOf('.', path.Length + 1) < 0);
}

/// <summary>A search parameter: its name, type (token, string, date, reference, quantity, number, uri, composite, special), FHIRPath expression and, for references, the target resources.</summary>
public sealed record SearchParam(string Name, string Type, string Expression, IReadOnlyList<string> Targets);

/// <summary>A code in a value set, with its display and code system.</summary>
public sealed record Concept(string Code, string Display, string System);

/// <summary>
/// Where an element sits in the definitions: a type, and the path inside it. A data type's own elements are at its
/// name ("HumanName"); a resource's backbone elements are at their path ("Patient.contact").
/// </summary>
public readonly record struct Position(TypeDef Type, string Path)
{
    public override string ToString() => Path;
}

/// <summary>
/// The FHIR R4 (4.0.1) definitions, read from <c>r4.json.gz</c>, which <c>tools/make_definitions.py</c> builds from the
/// specification's own StructureDefinitions, value sets and search parameters (published by HL7 under CC0).
/// </summary>
public static class R4
{
    public const string Version = "4.0.1";

    private static readonly Lazy<Store> Data = new(Read);

    private sealed record Store(Dictionary<string, TypeDef> Types, Dictionary<string, IReadOnlyList<Concept>> ValueSets, Dictionary<string, IReadOnlyList<SearchParam>> Search);

    private static Store Read()
    {
        using var stream = typeof(R4).Assembly.GetManifestResourceStream("AVAFHIRExplorer.Core.Definitions.r4.json.gz")
            ?? throw new InvalidOperationException("The FHIR R4 definitions (r4.json.gz) are missing from the build.");
        using var gz = new GZipStream(stream, CompressionMode.Decompress);
        using var doc = JsonDocument.Parse(gz);
        var root = doc.RootElement;
        var types = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
        foreach (var t in root.GetProperty("types").EnumerateObject())
        {
            var elements = new List<ElementDef>();
            foreach (var row in t.Value.GetProperty("elements").EnumerateArray())
            {
                var a = row.EnumerateArray().ToList();
                var rules = a.Count > 6 ? RulesOf(a[6]) : [];
                elements.Add(new ElementDef(a[0].GetString()!, a[1].GetInt32(), a[2].GetString()!, a[3].EnumerateArray().Select(x => x.GetString()!).ToList(),
                    a[4].GetString() ?? "", a[5].ValueKind == JsonValueKind.String ? a[5].GetString() : null, rules));
            }
            var v = t.Value;
            types[t.Name] = new TypeDef(t.Name, v.GetProperty("kind").GetString()!, v.GetProperty("base").ValueKind == JsonValueKind.String ? v.GetProperty("base").GetString() : null,
                v.GetProperty("abstract").GetBoolean(), v.GetProperty("short").GetString() ?? "", elements, RulesOf(v.GetProperty("rules")));
        }
        var sets = new Dictionary<string, IReadOnlyList<Concept>>(StringComparer.Ordinal);
        foreach (var vs in root.GetProperty("valuesets").EnumerateObject())
            sets[vs.Name] = vs.Value.EnumerateArray().Select(c => new Concept(c[0].GetString()!, c[1].GetString() ?? "", c[2].GetString() ?? "")).ToList();
        var search = new Dictionary<string, IReadOnlyList<SearchParam>>(StringComparer.Ordinal);
        foreach (var s in root.GetProperty("search").EnumerateObject())
            search[s.Name] = s.Value.EnumerateArray().Select(p => new SearchParam(p[0].GetString()!, p[1].GetString()!, p[2].GetString() ?? "", p[3].EnumerateArray().Select(x => x.GetString()!).ToList())).ToList();
        return new Store(types, sets, search);
    }

    private static List<Rule> RulesOf(JsonElement e) =>
        e.ValueKind != JsonValueKind.Array ? [] : e.EnumerateArray().Select(r => new Rule(r[0].GetString()!, r[1].GetString()!, r[2].GetString() ?? "", r[3].GetString()!)).ToList();

    /// <summary>A resource, data type or primitive by name ("Patient", "HumanName", "date"), or null.</summary>
    public static TypeDef? Type(string? name) => name != null && Data.Value.Types.TryGetValue(name, out var t) ? t : null;

    public static bool IsResource(string? name) => Type(name) is { IsResource: true };

    /// <summary>Every resource type that can be instantiated, in alphabetical order.</summary>
    public static IEnumerable<string> Resources => Data.Value.Types.Values.Where(t => t.IsResource && !t.Abstract).Select(t => t.Name).Order(StringComparer.Ordinal);

    public static IEnumerable<TypeDef> AllTypes => Data.Value.Types.Values;

    /// <summary>The codes of a required value set the definitions can list, or null.</summary>
    public static IReadOnlyList<Concept>? ValueSet(string? url) => url != null && Data.Value.ValueSets.TryGetValue(url.Split('|')[0], out var v) ? v : null;

    private static readonly Lazy<Dictionary<(string System, string Code), string>> Displays = new(() =>
    {
        var d = new Dictionary<(string, string), string>();
        foreach (var set in Data.Value.ValueSets.Values)
            foreach (var c in set)
                if (c.Display.Length > 0) d.TryAdd((c.System, c.Code), c.Display);
        return d;
    });

    /// <summary>What a code from one of FHIR's own code systems means ("http://hl7.org/fhir/administrative-gender", "female" → "Female"), or null.</summary>
    public static string? CodeDisplay(string system, string code) => Displays.Value.GetValueOrDefault((system, code));

    /// <summary>A code's display in a value set ("female" → "Female"), or null.</summary>
    public static string? Display(string? valueSet, string? code) =>
        code == null ? null : ValueSet(valueSet)?.FirstOrDefault(c => c.Code == code)?.Display is { Length: > 0 } d ? d : null;

    /// <summary>The search parameters of a resource type, its own and the ones every resource has (_id, _lastUpdated…).</summary>
    public static IReadOnlyList<SearchParam> SearchParams(string resourceType)
    {
        var s = Data.Value.Search;
        var list = new List<SearchParam>();
        if (s.TryGetValue(resourceType, out var own)) list.AddRange(own);
        foreach (var b in new[] { "DomainResource", "Resource" })
            if (s.TryGetValue(b, out var inherited)) list.AddRange(inherited.Where(p => list.All(x => x.Name != p.Name)));
        return list;
    }

    public static SearchParam? SearchParam(string resourceType, string name) => SearchParams(resourceType).FirstOrDefault(p => p.Name == name);

    /// <summary>The base types of a type, nearest first (Patient: DomainResource, Resource).</summary>
    public static IEnumerable<TypeDef> Bases(TypeDef t)
    {
        for (var b = Type(t.Base); b != null; b = Type(b.Base)) yield return b;
    }

    /// <summary>Whether <paramref name="type"/> is <paramref name="ancestor"/> or derives from it (Patient is a Resource).</summary>
    public static bool Is(string type, string ancestor) =>
        type == ancestor || Type(type) is { } t && Bases(t).Any(b => b.Name == ancestor);

    /// <summary>Where a resource's own elements are.</summary>
    public static Position? Root(string resourceType) => Type(resourceType) is { } t ? new Position(t, t.Name) : null;

    /// <summary>
    /// The element a JSON property names under a position, and the type it has there: a choice element by its
    /// type ("valueQuantity" gives value[x] as Quantity). Null when the definitions have no such element.
    /// </summary>
    public static (ElementDef Element, string Type)? Child(Position at, string name)
    {
        if (at.Type.ByPath.TryGetValue($"{at.Path}.{name}", out var e))
        {
            var type = e.Types.Count > 0 ? ElementDef.TypeCode(e.Types[0]) : "Element";
            return (e, type);
        }
        foreach (var c in at.Type.ChildrenOf(at.Path))
        {
            if (!c.IsChoice || !name.StartsWith(c.BaseName, StringComparison.Ordinal) || name.Length == c.BaseName.Length) continue;
            var rest = name[c.BaseName.Length..];
            foreach (var t in c.TypeCodes)
                if (string.Equals(t, rest, StringComparison.OrdinalIgnoreCase)) return (c, t);
        }
        return null;
    }

    /// <summary>Where an element's own children are, given its definition and the type it has.</summary>
    public static Position? Into(Position at, ElementDef e, string type)
    {
        if (e.Types.Count == 1 && e.Types[0].StartsWith('@'))
        {
            var target = e.Types[0][1..];
            var owner = Type(target.Split('.')[0]);
            return owner != null ? new Position(owner, target) : null;
        }
        if (type is "BackboneElement" or "Element" && at.Type.ChildrenOf(e.Path).Any()) return new Position(at.Type, e.Path);
        return Type(type) is { } t ? new Position(t, t.Name) : null;
    }

    /// <summary>Whether a type is one of FHIR's primitives (string, date, code…).</summary>
    public static bool IsPrimitive(string type) => Type(type) is { IsPrimitive: true } || type.StartsWith("System.", StringComparison.Ordinal);
}
