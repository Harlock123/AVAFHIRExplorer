using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core;

/// <summary>A resource and the file (or server result) it's in.</summary>
public sealed record Located(FhirFile File, FhirResource Resource)
{
    public string Label => Resource.Label;
}

/// <summary>
/// Every resource of the open files and server results, indexed so a reference resolves: within its own file first
/// (by fullUrl or "Type/id"), then in any other open file by "Type/id". Contained resources ("#id") resolve within
/// their container.
/// </summary>
public sealed class FhirLibrary
{
    private readonly Dictionary<string, Located> _byReference = new(StringComparer.Ordinal);
    private readonly Dictionary<FhirResource, FhirFile> _fileOf = new(ReferenceEqualityComparer.Instance);

    public FhirLibrary(IEnumerable<FhirFile> files)
    {
        Files = files.ToList();
        foreach (var f in Files)
            foreach (var r in f.Resources)
            {
                _fileOf[r] = f;
                if (r.Id != null) _byReference.TryAdd(r.Reference, new Located(f, r));
            }
    }

    public static FhirLibrary Of(params FhirFile[] files) => new(files);

    public IReadOnlyList<FhirFile> Files { get; }

    /// <summary>Every resource, file by file, in order.</summary>
    public IEnumerable<Located> All => Files.SelectMany(f => f.Resources.Select(r => new Located(f, r)));

    public FhirFile? FileOf(FhirResource r) => _fileOf.GetValueOrDefault(r);

    public Located? Locate(FhirResource r) => FileOf(r) is { } f ? new Located(f, r) : null;

    /// <summary>The resource a reference names, seen from <paramref name="from"/> (its file and resource), or null.</summary>
    public Located? Resolve(string? reference, FhirResource? from = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var r = reference.Trim();
        var file = from != null ? FileOf(from) : null;
        if (r.StartsWith('#') && from != null)
        {
            var c = Contained(from, r[1..]);
            return c != null && file != null ? new Located(file, c) : null;
        }
        if (file?.Document.Resolve(r) is { } same) return new Located(file, same);
        var parts = r.Split('/');
        if (parts.Length >= 2)
        {
            var (type, id) = (parts[^2], parts[^1]);
            if (parts.Length >= 4 && parts[^2] == "_history") (type, id) = (parts[^4], parts[^3]);
            if (_byReference.TryGetValue($"{type}/{id}", out var hit)) return hit;
        }
        foreach (var f in Files)
            if (f != file && f.Document.Resolve(r) is { } other) return new Located(f, other);
        return null;
    }

    /// <summary>A resource contained in another, by its local id.</summary>
    public static FhirResource? Contained(FhirResource container, string id)
    {
        if (container.Json["contained"] is not System.Text.Json.Nodes.JsonArray list) return null;
        var i = 0;
        foreach (var c in list.OfType<System.Text.Json.Nodes.JsonObject>())
        {
            i++;
            if ((string?)c["id"] == id) return new FhirResource(i, c, "#" + id);
        }
        return null;
    }
}
