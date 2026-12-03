using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core;

/// <summary>What <see cref="Deidentifier.Apply"/> replaced, and the text it made.</summary>
public sealed record Deidentified(string Text, int Names, int Identifiers, int Dates, int Addresses, int Contacts, int Notes)
{
    public int Total => Names + Identifiers + Dates + Addresses + Contacts + Notes;

    /// <summary>"2 names, 5 identifiers, 7 dates and 1 address": what was replaced, leaving out what wasn't.</summary>
    public string Summary
    {
        get
        {
            var parts = new[] { (Names, "name"), (Identifiers, "identifier"), (Dates, "date"), (Addresses, "address"), (Contacts, "contact detail"), (Notes, "note") }
                .Where(p => p.Item1 > 0)
                .Select(p => $"{p.Item1} {p.Item2}{(p.Item1 == 1 ? "" : p.Item2.EndsWith("ss") ? "es" : "s")}")
                .ToList();
            return parts.Count switch
            {
                0 => "nothing to replace",
                1 => parts[0],
                _ => string.Join(", ", parts[..^1]) + " and " + parts[^1],
            };
        }
    }
}

/// <summary>
/// Replaces the identifiers HIPAA's Safe Harbor method lists in FHIR resources, so a file can be shared, used as test
/// data or read by an AI model. The approach is HL7 Explorer's (and X12 Explorer's before it):
/// <list type="bullet">
/// <item>people's names (Patients and RelatedPersons, and the patient's contacts; practitioners and organisations stay),</item>
/// <item>identifiers (medical record numbers, SSNs, member and policy numbers, order and accession numbers), resource
///   ids and the references and fullUrls that use them,</item>
/// <item>street addresses and cities (ZIP codes keep their first three digits, or none where those cover fewer than
///   20,000 people), phone numbers and e-mail addresses,</item>
/// <item>dates, moved back by a number of days (30 to 180) that is the same for everything about one patient, so
///   intervals (age at admission, length of stay, time to result) stay true; anyone over 89 is shown as 90,</item>
/// <item>free text (narratives, notes and comments).</item>
/// </list>
/// Stand-ins are consistent: the same identifier or name gets the same replacement everywhere this instance sees it,
/// so references and files still match up. They come from a keyed hash with a random key, so they can't be reversed
/// without it. Codes, results, providers, facilities and the structure stay as they were.
/// </summary>
public sealed class Deidentifier
{
    private static readonly HashSet<string> SmallZips =
        ["036", "059", "063", "102", "203", "556", "692", "790", "821", "823", "830", "831", "878", "879", "884", "890", "893"];

    private static readonly string[] LastNames =
    [
        "ASHFORD", "BELLAMY", "CARVER", "DALTON", "ELLERY", "FAIRBANK", "GARLAND", "HADLEY", "IVERSON", "JARRETT",
        "KENDRICK", "LANGLEY", "MERCER", "NORWOOD", "OAKLEY", "PRESCOTT", "QUINLAN", "RADCLIFF", "SUTTON", "TALBOT",
        "UPTON", "VANCE", "WHITLOCK", "YARDLEY", "ABERNATHY", "BRADDOCK", "CHANDLER", "DRUMMOND", "EASTON", "FENWICK",
        "GRAYSON", "HOLLOWAY",
    ];

    private static readonly string[] FirstNames =
    [
        "ALEX", "BLAIR", "CAMERON", "DANA", "ELLIS", "FRANCIS", "GALE", "HAYDEN", "JORDAN", "KENDALL", "LANE", "MORGAN",
        "NOEL", "PARKER", "QUINN", "REESE", "SAWYER", "TAYLOR", "AVERY", "BAILEY", "CASEY", "DREW", "EMERSON", "FINLEY",
        "HARPER", "JESSIE", "KAI", "LOGAN", "MARLOWE", "PEYTON", "RILEY", "SKYLER",
    ];

    private static readonly string[] Streets = ["MAPLE", "OAK", "CEDAR", "ELM", "PINE", "BIRCH", "WILLOW", "ASPEN", "CHESTNUT", "SPRUCE", "LAUREL", "HAWTHORN"];

    private readonly byte[] _key;
    private readonly DateOnly _today;

    /// <param name="key">The key stand-ins are made with; a random one when null. The same key gives the same stand-ins.</param>
    /// <param name="today">The date ages are worked out from; today when null.</param>
    public Deidentifier(byte[]? key = null, DateOnly? today = null)
    {
        _key = key ?? RandomNumberGenerator.GetBytes(32);
        _today = today ?? DateOnly.FromDateTime(DateTime.Today);
    }

    /// <summary>How many days the dates about one patient move by (negative: back), between 30 and 180.</summary>
    public int ShiftDays(string patientKey) => -(30 + (int)(Hash("shift:" + patientKey.Trim().ToUpperInvariant()) % 151));

    public Deidentified Load(string path) => Apply(File.ReadAllText(path));

    /// <summary>De-identifies a FHIR file's text: JSON and XML come back as indented JSON, NDJSON as NDJSON.</summary>
    public Deidentified Apply(string text) => ApplyFhir(text);

    // ───────────────────────────── FHIR ─────────────────────────────

    private static readonly Regex FhirDate = new(@"^\d{4}-\d{2}-\d{2}(T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})?)?$", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Organisational = ["Practitioner", "PractitionerRole", "Organization", "Location"];
    private static readonly HashSet<string> People = ["Patient", "RelatedPerson"];
    private static readonly HashSet<string> NotDates = ["system", "code", "version", "url", "reference", "fullUrl", "id", "display", "unit"];

    /// <summary>De-identifies a FHIR Bundle or resource (JSON or XML); the result is indented JSON.</summary>
    public Deidentified ApplyFhir(string text)
    {
        var doc = FhirDocument.Parse(text);
        var counts = new Counts();
        var root = doc.Root;
        // Each resource's patient, for the shift: a Patient's own key, else the patient it refers to.
        var keys = new Dictionary<FhirResource, string>();
        foreach (var r in doc.Resources)
        {
            var patient = r.Type == "Patient" ? r : doc.Resolve(r.PatientReference);
            keys[r] = patient != null ? FhirPatientKey(patient) : r.PatientReference ?? "";
        }
        if (root["entry"] is JsonArray entries)
            foreach (var entry in entries.OfType<JsonObject>())
                if ((string?)entry["fullUrl"] is { } url)
                {
                    entry["fullUrl"] = NewUrl(url);
                    counts.Identifiers++;
                }
        foreach (var r in doc.Resources) Walk(r.Json, r.Type, keys[r], [], counts);
        if (doc.IsBundle)
        {
            // The Bundle's links (self, next…) name the request, which can carry ids and search values.
            foreach (var link in (root["link"] as JsonArray ?? []).OfType<JsonObject>())
                if ((string?)link["url"] is { } linkUrl)
                {
                    link["url"] = NewLinkUrl(linkUrl);
                    counts.Identifiers++;
                }
            if ((string?)root["id"] is { } bundleId) { root["id"] = NewId(bundleId); counts.Identifiers++; }
            if ((string?)root["timestamp"] is { } ts && ShiftFhir(ts, ShiftDays("")) is { } moved) { root["timestamp"] = moved; counts.Dates++; }
            if (root["identifier"] is JsonObject bid && (string?)bid["value"] is { } v) { bid["value"] = Code("id:", v); counts.Identifiers++; }
        }
        if (doc.Format == FhirFormat.Ndjson) return counts.Result(Bundles.Ndjson(doc.Resources));
        return counts.Result(Bundles.Json(root));
    }

    /// <summary>A FHIR Patient's key: its medical record number (or first identifier), else its id.</summary>
    public static string FhirPatientKey(FhirResource patient)
    {
        if (patient.Json["identifier"] is JsonArray ids)
        {
            var mr = ids.OfType<JsonObject>().FirstOrDefault(i => (i["type"]?["coding"] as JsonArray)?.OfType<JsonObject>().Any(c => (string?)c["code"] == "MR") == true);
            if ((string?)(mr ?? ids.OfType<JsonObject>().FirstOrDefault())?["value"] is { Length: > 0 } v) return v.Trim();
        }
        return patient.Id ?? "";
    }

    private void Walk(JsonObject o, string type, string key, List<string> path, Counts counts)
    {
        var person = People.Contains(type) && (path.Count == 0 || path[0] is "contact");
        foreach (var name in o.Select(p => p.Key).ToList())
        {
            var value = o[name];
            var here = new List<string>(path) { name };
            switch (name)
            {
                case "id" when value is JsonValue:
                    o[name] = NewId((string)value!);
                    counts.Identifiers++;
                    continue;
                case "reference" when value is JsonValue:
                    o[name] = NewReference((string)value!);
                    continue;
                case "display" when value is JsonValue && (string?)o["reference"] is { } reference && (reference.StartsWith("Patient/") || reference.StartsWith("RelatedPerson/") || reference.StartsWith("urn:")):
                    o[name] = "PATIENT";
                    counts.Names++;
                    continue;
                case "identifier" when !Organisational.Contains(type):
                    foreach (var id in Items(value))
                        if ((string?)id["value"] is { Length: > 0 } v) { id["value"] = Code("id:", v); counts.Identifiers++; }
                    continue;
                case "subscriberId" when value is JsonValue:
                    o[name] = Code("id:", (string)value!);
                    counts.Identifiers++;
                    continue;
                case "name" when person:
                    foreach (var n in Items(value)) { Name(n); counts.Names++; }
                    continue;
                case "telecom" when person:
                    foreach (var t in Items(value))
                        if ((string?)t["value"] is { Length: > 0 } v)
                        {
                            t["value"] = (string?)t["system"] == "email" ? $"person{Hash("mail:" + v) % 10000:0000}@example.com" : Code("tel:", v);
                            counts.Contacts++;
                        }
                    continue;
                case "address" or "valueAddress" when person:
                    foreach (var a in Items(value)) { Address(a); counts.Addresses++; }
                    continue;
                case "photo" when person:
                    o.Remove(name);
                    continue;
                case "text" when value is JsonObject narrative && narrative["div"] != null:
                    narrative["div"] = "<div xmlns=\"http://www.w3.org/1999/xhtml\">Narrative removed</div>";
                    counts.Notes++;
                    continue;
                case "note" when value is JsonArray notes:
                    foreach (var n in notes.OfType<JsonObject>())
                        if (n["text"] != null) { n["text"] = "NOTE REMOVED"; counts.Notes++; }
                    continue;
                case "comment" when value is JsonValue:
                    o[name] = "NOTE REMOVED";
                    counts.Notes++;
                    continue;
            }
            switch (value)
            {
                case JsonObject child:
                    Walk(child, type, key, here, counts);
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonObject item) Walk(item, type, key, here, counts);
                        else if (array[i] is JsonValue v && !NotDates.Contains(name) && v.TryGetValue<string>(out var s) && ShiftFhir(s, ShiftDays(key)) is { } moved)
                        {
                            array[i] = moved;
                            counts.Dates++;
                        }
                    }
                    break;
                case JsonValue v when !NotDates.Contains(name) && v.TryGetValue<string>(out var s) && FhirDate.IsMatch(s):
                    var shifted = ShiftFhir(s, ShiftDays(key));
                    if (shifted == null) break;
                    if (name == "birthDate") shifted = CapAgeIso(shifted);
                    o[name] = shifted;
                    counts.Dates++;
                    break;
            }
        }
    }

    private static IEnumerable<JsonObject> Items(JsonNode? n) => n switch
    {
        JsonArray a => a.OfType<JsonObject>(),
        JsonObject o => [o],
        _ => [],
    };

    private void Name(JsonObject n)
    {
        string? family = null;
        if ((string?)n["family"] is { Length: > 0 } f) n["family"] = family = Pick(LastNames, "last:" + f);
        var given = new List<string>();
        if (n["given"] is JsonArray g)
            for (var i = 0; i < g.Count; i++)
                if ((string?)g[i] is { Length: > 0 } x)
                {
                    var stand = Pick(FirstNames, (i == 0 ? "first:" : "middle:") + x);
                    if (i > 0) stand = stand[..1];
                    g[i] = stand;
                    given.Add(stand);
                }
        if (n["text"] != null) n["text"] = string.Join(" ", given.Append(family ?? "").Where(x => x.Length > 0));
    }

    private void Address(JsonObject a)
    {
        if (a["line"] is JsonArray lines)
        {
            var first = (string?)lines.FirstOrDefault() ?? "";
            a["line"] = new JsonArray($"{100 + (int)(Hash("house:" + first) % 900)} {Pick(Streets, "street:" + first)} ST");
        }
        if (a["city"] != null) a["city"] = "ANYTOWN";
        if ((string?)a["postalCode"] is { } zip) a["postalCode"] = Zip(zip);
        a.Remove("district");
        a.Remove("text");
    }

    private string? ShiftFhir(string value, int days)
    {
        if (!FhirDate.IsMatch(value)) return null;
        // A date that can't be (1985-02-30) can't be moved: its digits go, and it stays as wrong as it was.
        if (!DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return "0000-00-00" + value[10..];
        return d.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + value[10..];
    }

    private string CapAgeIso(string date)
    {
        if (!DateOnly.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return date;
        var age = _today.Year - d.Year - (_today.DayOfYear < d.DayOfYear ? 1 : 0);
        return age > 89 ? $"{_today.Year - 90:0000}-01-01" : date;
    }

    /// <summary>A resource id's stand-in: a UUID for a UUID, else the same shape.</summary>
    public string NewId(string id) =>
        Guid.TryParse(id, out _) ? new Guid(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes("rid:" + id.ToLowerInvariant()))[..16]).ToString() : Code("rid:", id);

    private string NewUrl(string url) => url.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase) ? "urn:uuid:" + NewId(url[9..]) : NewReference(url);

    /// <summary>A Bundle link's URL: the ids in its path replaced as references' are, and its query (search values) left out.</summary>
    private string NewLinkUrl(string url)
    {
        var at = url.IndexOf('?');
        var path = at >= 0 ? url[..at] : url;
        var parts = path.Split('/');
        for (var i = 0; i + 1 < parts.Length; i++)
            if (Definitions.R4.IsResource(parts[i]) && parts[i + 1].Length > 0 && parts[i + 1][0] is not ('$' or '_'))
                parts[i + 1] = NewId(parts[i + 1]);
        return string.Join('/', parts);
    }

    /// <summary>A reference with its id replaced as the resource's own id is: "Patient/abc", a urn:uuid, or a full URL.</summary>
    private string NewReference(string reference)
    {
        if (reference.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase)) return "urn:uuid:" + NewId(reference[9..]);
        if (reference.StartsWith('#')) return reference;
        var parts = reference.Split('/');
        if (parts.Length < 2) return reference;
        var idAt = parts.Length >= 4 && parts[^2] == "_history" ? parts.Length - 3 : parts.Length - 1;
        parts[idAt] = NewId(parts[idAt]);
        return string.Join('/', parts);
    }

    // ───────────────────────────── shared ─────────────────────────────

    private sealed class Counts
    {
        public int Names, Identifiers, Dates, Addresses, Contacts, Notes;

        public Deidentified Result(string text) => new(text, Names, Identifiers, Dates, Addresses, Contacts, Notes);
    }

    /// <summary>A ZIP code's first three digits, the rest zeros; all zeros where those three cover too few people.</summary>
    private static string Zip(string zip)
    {
        var z = zip.Trim();
        if (z.Length < 3) return new string('0', z.Length);
        var prefix = SmallZips.Contains(z[..3]) ? "000" : z[..3];
        return prefix + new string(z[3..].Select(c => char.IsAsciiDigit(c) ? '0' : c).ToArray());
    }

    /// <summary>
    /// A stand-in for <paramref name="value"/> of the same shape: each digit becomes a digit and each letter a letter
    /// of the same case, from a keyed hash, so the same value always gets the same stand-in.
    /// </summary>
    public string Code(string kind, string value)
    {
        var trimmed = value.Trim();
        var bytes = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(kind + trimmed));
        var result = new StringBuilder(trimmed.Length);
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            var b = bytes[i % bytes.Length] + i / bytes.Length;
            result.Append(c switch
            {
                >= '0' and <= '9' => (char)('0' + b % 10),
                >= 'A' and <= 'Z' => (char)('A' + b % 26),
                >= 'a' and <= 'z' => (char)('a' + b % 26),
                _ => c,
            });
        }
        return result.ToString();
    }

    private string Pick(string[] list, string value) => list[Hash(value.ToUpperInvariant()) % (ulong)list.Length];

    private ulong Hash(string value) => BitConverter.ToUInt64(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value)));
}
