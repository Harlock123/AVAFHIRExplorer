using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core;

/// <summary>A reference from one resource to another: where it is ("Observation.subject"), what it says, and what it points to when that's open.</summary>
public sealed record Link(Located From, string Path, string Reference, Located? To)
{
    public bool Resolved => To != null;
}

/// <summary>The references between the open resources: what a resource refers to, what refers to it, and the ones that lead nowhere.</summary>
public static class References
{
    /// <summary>Every reference in a piece of a resource: its path and the reference text (contained resources' too).</summary>
    public static IEnumerable<(string Path, string Reference)> Of(JsonNode? n, string path)
    {
        switch (n)
        {
            case JsonObject o:
                if ((string?)o["reference"] is { } r) yield return (path, r);
                foreach (var (k, v) in o)
                    if (k != "reference")
                        foreach (var x in Of(v, $"{path}.{k}")) yield return x;
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    foreach (var x in Of(a[i], $"{path}[{i}]")) yield return x;
                break;
        }
    }

    /// <summary>What a resource refers to.</summary>
    public static List<Link> From(FhirLibrary lib, Located item) =>
        Of(item.Resource.Json, item.Resource.Type).Select(x => new Link(item, x.Path, x.Reference, lib.Resolve(x.Reference, item.Resource))).ToList();

    /// <summary>What refers to a resource, from every open file.</summary>
    public static List<Link> To(FhirLibrary lib, Located item)
    {
        var links = new List<Link>();
        foreach (var other in lib.All)
        {
            if (other.Resource == item.Resource) continue;
            foreach (var (path, reference) in Of(other.Resource.Json, other.Resource.Type))
                if (lib.Resolve(reference, other.Resource)?.Resource == item.Resource) links.Add(new Link(other, path, reference, item));
        }
        return links;
    }

    /// <summary>References that don't resolve to any open resource (contained and absolute URLs are counted too).</summary>
    public static List<Link> Dangling(FhirLibrary lib) =>
        lib.All.SelectMany(l => From(lib, l)).Where(x => !x.Resolved).ToList();
}
