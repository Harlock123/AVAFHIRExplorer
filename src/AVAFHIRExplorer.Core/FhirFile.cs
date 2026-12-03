using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core;

/// <summary>Where a file's resources came from.</summary>
public enum Origin { File, Server }

/// <summary>
/// An open source of FHIR resources: a file (JSON, XML or bulk-data NDJSON), or a page of results fetched from a FHIR
/// server. Read as written, or de-identified as it was read. The window, the search, the chart and the agents' tools
/// all work on these.
/// </summary>
public sealed class FhirFile
{
    private FhirFile(string path, string text, FhirDocument document, Origin origin, bool deidentified)
    {
        Path = path;
        Text = text;
        Document = document;
        Origin = origin;
        Format = document.Format;
        Deidentified = deidentified;
    }

    /// <summary>The file's path (full in the window, relative for the agents' tools), or for server results the URL fetched.</summary>
    public string Path { get; }

    public string Name => Origin == Origin.Server ? ServerName(Path) : System.IO.Path.GetFileName(Path);

    /// <summary>The text that was parsed (the de-identified text when <see cref="Deidentified"/>).</summary>
    public string Text { get; }

    public FhirDocument Document { get; }

    public Origin Origin { get; }

    public bool Deidentified { get; }

    public IReadOnlyList<FhirResource> Resources => Document.Resources;

    /// <summary>A server page's "next" link as the server gave it, for paging when what's shown is de-identified.</summary>
    public string? ServerNext { get; internal set; }

    /// <summary>The format the file is written in (a de-identified XML file is still XML, though it's read as JSON).</summary>
    public FhirFormat Format { get; private init; }

    /// <summary>Whether <paramref name="text"/> is FHIR: JSON with a resourceType, NDJSON, or FHIR XML.</summary>
    public static bool Looks(string text) => FhirDocument.Looks(text);

    /// <summary>Whether the file at <paramref name="path"/> starts like FHIR (reads only its first few KB).</summary>
    public static bool LooksLike(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[4096];
            var n = reader.Read(buffer, 0, buffer.Length);
            return Looks(new string(buffer, 0, n));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads a file, de-identifying it first when <paramref name="deidentifier"/> is given.</summary>
    public static FhirFile Load(string path, Deidentifier? deidentifier = null, string? name = null) =>
        Parse(File.ReadAllText(path), name ?? path, deidentifier);

    public static FhirFile Parse(string text, string path, Deidentifier? deidentifier = null, Origin origin = Origin.File)
    {
        if (!Looks(text)) throw new FormatException($"{System.IO.Path.GetFileName(path)} isn't FHIR: JSON with a resourceType, NDJSON (one resource a line) or FHIR XML.");
        var source = deidentifier != null ? deidentifier.Apply(text).Text : text;
        var document = FhirDocument.Parse(source);
        var format = deidentifier == null ? document.Format : text.TrimStart().StartsWith('<') ? FhirFormat.Xml : FhirDocument.IsNdjson(text.Trim()) ? FhirFormat.Ndjson : FhirFormat.Json;
        return new FhirFile(path, source, document, origin, deidentifier != null) { Format = format };
    }

    /// <summary>Resource <paramref name="number"/> (from 1).</summary>
    public FhirResource Resource(int number)
    {
        if (number < 1 || number > Resources.Count) throw new ArgumentException($"{Name} has {Resources.Count} resource{(Resources.Count == 1 ? "" : "s")}; {number} isn't one of them (they count from 1).");
        return Resources[number - 1];
    }

    /// <summary>What it holds, in a line: "a FHIR searchset Bundle of 6 resources", "a Patient", "40 resources (NDJSON)".</summary>
    public string Summary
    {
        get
        {
            var d = Document;
            var of = $"{d.Resources.Count} resource{(d.Resources.Count == 1 ? "" : "s")}";
            if (d.Format == FhirFormat.Ndjson) return $"{of} (NDJSON)";
            if (d.IsBundle) return $"a {d.BundleType} Bundle of {of}{(d.Total is { } t && t != d.Resources.Count ? $" ({t} in all)" : "")}";
            return $"a {d.Resources[0].Type}{(d.FromXml ? " (XML)" : "")}";
        }
    }

    /// <summary>A short name for a server request: "Patient?name=smith" from its URL.</summary>
    public static string ServerName(string url)
    {
        var u = url;
        var scheme = u.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0) u = u[(scheme + 3)..];
        var parts = u.Split('?', 2);
        var segs = parts[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var resourceAt = Array.FindIndex(segs, Definitions.R4.IsResource);
        var tail = resourceAt >= 0 ? string.Join('/', segs[resourceAt..]) : segs.LastOrDefault() ?? u;
        return parts.Length > 1 ? $"{tail}?{parts[1]}" : tail;
    }
}
