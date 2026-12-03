using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AVAFHIRExplorer.Core.Fhir;

/// <summary>Writing FHIR: indented JSON, NDJSON, and Bundles made from resources, or split into them.</summary>
public static class Bundles
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Json(JsonNode n) => n.ToJsonString(Indented);

    public static string Line(JsonNode n) => n.ToJsonString(Compact);

    /// <summary>Resources as NDJSON: one on each line.</summary>
    public static string Ndjson(IEnumerable<FhirResource> resources) => string.Concat(resources.Select(r => Line(r.Json) + "\n"));

    /// <summary>A stable urn:uuid for a resource, made from its type and id (so the same input gives the same Bundle).</summary>
    public static string Urn(FhirResource r, int index) =>
        "urn:uuid:" + new Guid(MD5.HashData(Encoding.UTF8.GetBytes(r.Id != null ? r.Reference : $"{r.Type}#{index}:{Line(r.Json)}")));

    /// <summary>
    /// A Bundle of resources: a collection, or a transaction or batch with a request for each entry (PUT Type/id when
    /// the resource has an id, POST Type when it hasn't).
    /// </summary>
    public static JsonObject Make(IEnumerable<FhirResource> resources, string type = "collection")
    {
        if (type is not ("collection" or "transaction" or "batch" or "searchset" or "document" or "message"))
            throw new ArgumentException($"\"{type}\" isn't a Bundle type to make (collection, transaction, batch).");
        var entries = new JsonArray();
        var i = 0;
        foreach (var r in resources)
        {
            i++;
            var entry = new JsonObject { ["fullUrl"] = r.FullUrl ?? Urn(r, i), ["resource"] = r.Json.DeepClone() };
            if (type is "transaction" or "batch")
                entry["request"] = r.Id != null
                    ? new JsonObject { ["method"] = "PUT", ["url"] = r.Reference }
                    : new JsonObject { ["method"] = "POST", ["url"] = r.Type };
            entries.Add(entry);
        }
        return new JsonObject
        {
            ["resourceType"] = "Bundle",
            ["type"] = type,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            ["entry"] = entries,
        };
    }

    /// <summary>A file name for one resource, as Split writes it: "Patient-p1.json", or the type and its number without an id.</summary>
    public static string FileName(FhirResource r, string extension = ".json")
    {
        var name = r.Id != null ? $"{r.Type}-{r.Id}" : $"{r.Type}-{r.Number}";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name + extension;
    }
}
