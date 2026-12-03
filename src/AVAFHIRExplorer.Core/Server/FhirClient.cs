using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core.Server;

/// <summary>How to sign in to a FHIR server: not at all, with a bearer token, or with a user name and password.</summary>
public sealed record ServerAuth(string Kind = "none", string? Token = null, string? User = null, string? Password = null)
{
    public static readonly ServerAuth None = new();
}

/// <summary>A server's answer that wasn't a success: its HTTP status, and its OperationOutcome's issues in words.</summary>
public sealed class FhirServerException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>What a server says about itself in its CapabilityStatement.</summary>
public sealed record ServerInfo(string Software, string FhirVersion, IReadOnlyList<ServerResource> Resources)
{
    public string Summary => $"{Software}, FHIR {FhirVersion}, {Resources.Count} resource types";
}

public sealed record ServerResource(string Type, IReadOnlyList<string> Interactions, IReadOnlyList<string> SearchParams);

/// <summary>
/// Reads from a FHIR server over its REST API: the CapabilityStatement, searches (following the Bundle's next links),
/// reads, histories and a patient's <c>$everything</c>. It only ever sends GET requests: the explorer reads servers,
/// it never changes them. Each answer becomes a <see cref="FhirFile"/> named by the URL it came from.
/// </summary>
public sealed class FhirClient : IDisposable
{
    private readonly HttpClient _http;

    public FhirClient(string baseUrl, ServerAuth? auth = null, HttpMessageHandler? handler = null)
    {
        var b = baseUrl.Trim();
        if (!Uri.TryCreate(b.EndsWith('/') ? b : b + "/", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"\"{baseUrl}\" isn't a server address (https://server/fhir).");
        Base = uri;
        _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(60);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/fhir+json"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json", 0.9));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AVAFHIRExplorer", typeof(FhirClient).Assembly.GetName().Version?.ToString(3) ?? "1"));
        Auth = auth ?? ServerAuth.None;
        switch (Auth.Kind)
        {
            case "bearer" when !string.IsNullOrEmpty(Auth.Token):
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Auth.Token);
                break;
            case "basic" when Auth.User != null:
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Auth.User}:{Auth.Password}")));
                break;
        }
    }

    public Uri Base { get; }

    public ServerAuth Auth { get; }

    /// <summary>The full URL of a request relative to the server ("Patient?name=smith"), or an absolute one on the same server.</summary>
    public Uri UrlOf(string request)
    {
        var r = request.Trim();
        if (Uri.TryCreate(r, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
        {
            if (!string.Equals(abs.Host, Base.Host, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{abs} isn't on the connected server ({Base.Host}).");
            return abs;
        }
        return new Uri(Base, r.TrimStart('/'));
    }

    /// <summary>GETs a request and reads the answer as FHIR.</summary>
    public async Task<FhirFile> GetAsync(string request, Deidentifier? deidentifier = null, CancellationToken cancel = default)
    {
        var url = UrlOf(request);
        using var response = await _http.GetAsync(url, cancel).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new FhirServerException((int)response.StatusCode, $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}{Outcome(text)}");
        if (!FhirFile.Looks(text)) throw new FhirServerException((int)response.StatusCode, "The server's answer isn't FHIR JSON or XML.");
        var file = FhirFile.Parse(text, url.ToString(), deidentifier, Origin.Server);
        file.ServerNext = deidentifier != null ? FhirDocument.Parse(text).Link("next") : file.Document.Link("next");
        return file;
    }

    /// <summary>An OperationOutcome's issues in words, after a colon, or nothing.</summary>
    private static string Outcome(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject o && (string?)o["resourceType"] == "OperationOutcome" && o["issue"] is JsonArray issues)
                return ": " + string.Join("; ", issues.OfType<JsonObject>().Select(i => (string?)i["diagnostics"] ?? (string?)i["details"]?["text"] ?? (string?)i["code"]).Where(x => x != null));
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return text.Length is > 0 and < 200 ? ": " + text : ".";
    }

    public Task<FhirFile> CapabilitiesAsync(CancellationToken cancel = default) => GetAsync("metadata", null, cancel);

    /// <summary>A search, "Patient?name=smith" or "Observation?patient=123&amp;_count=50".</summary>
    public Task<FhirFile> SearchAsync(string query, Deidentifier? deidentifier = null, CancellationToken cancel = default) => GetAsync(query, deidentifier, cancel);

    /// <summary>The next page of a searchset (its Bundle's "next" link), or null on the last.</summary>
    public async Task<FhirFile?> NextAsync(FhirFile page, Deidentifier? deidentifier = null, CancellationToken cancel = default) =>
        (page.ServerNext ?? page.Document.Link("next")) is { } next ? await GetAsync(next, deidentifier, cancel).ConfigureAwait(false) : null;

    public Task<FhirFile> ReadAsync(string reference, Deidentifier? deidentifier = null, CancellationToken cancel = default) => GetAsync(reference, deidentifier, cancel);

    public Task<FhirFile> HistoryAsync(string reference, Deidentifier? deidentifier = null, CancellationToken cancel = default) =>
        GetAsync(reference.TrimEnd('/') + "/_history", deidentifier, cancel);

    /// <summary>Everything the server holds about a patient ($everything).</summary>
    public Task<FhirFile> EverythingAsync(string patientId, Deidentifier? deidentifier = null, CancellationToken cancel = default) =>
        GetAsync($"Patient/{Uri.EscapeDataString(patientId.Replace("Patient/", "", StringComparison.Ordinal))}/$everything", deidentifier, cancel);

    /// <summary>Reads a CapabilityStatement: the server's software, FHIR version, and each resource type with its interactions and search parameters.</summary>
    public static ServerInfo Describe(FhirFile capabilities)
    {
        var c = capabilities.Document.Root;
        var software = $"{(string?)c["software"]?["name"] ?? (string?)c["name"] ?? "A FHIR server"} {(string?)c["software"]?["version"]}".Trim();
        var resources = new List<ServerResource>();
        foreach (var rest in (c["rest"] as JsonArray)?.OfType<JsonObject>() ?? [])
            foreach (var r in (rest["resource"] as JsonArray)?.OfType<JsonObject>() ?? [])
                resources.Add(new ServerResource((string?)r["type"] ?? "",
                    (r["interaction"] as JsonArray)?.OfType<JsonObject>().Select(i => (string?)i["code"]).OfType<string>().ToList() ?? [],
                    (r["searchParam"] as JsonArray)?.OfType<JsonObject>().Select(i => (string?)i["name"]).OfType<string>().ToList() ?? []));
        return new ServerInfo(software, (string?)c["fhirVersion"] ?? "?", resources.OrderBy(r => r.Type, StringComparer.Ordinal).ToList());
    }

    public void Dispose() => _http.Dispose();
}
