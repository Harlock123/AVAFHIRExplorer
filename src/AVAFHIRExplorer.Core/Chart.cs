using System.Globalization;
using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Core;

/// <summary>A patient found in the open files, and how many resources are about them.</summary>
public sealed record PatientSeen(Located Patient, string Name, string Mrn, int Resources)
{
    public string Reference => Patient.Resource.Reference;
}

/// <summary>A line of a patient's chart: when, what, more detail, its status, whether it's abnormal, and the resource.</summary>
public sealed record ChartRow(string Section, DateTime? When, string WhenText, string What, string Detail, string Status, bool Abnormal, Located Item)
{
    public string Iso => When is { } w ? (WhenText.Length <= 10 ? w.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : w.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)) : "";
}

/// <summary>One test's results over time: its code, name and unit, each point, and the reference range.</summary>
public sealed record Series(string Code, string Name, string Unit, string Category, IReadOnlyList<SeriesPoint> Points, decimal? Low, decimal? High)
{
    public SeriesPoint Latest => Points[^1];
}

public sealed record SeriesPoint(DateTime When, decimal Value, string Text, bool Abnormal, Located Item);

/// <summary>A patient's chart from the open files: who they are, and everything about them, sorted into sections.</summary>
public sealed class PatientChart
{
    public required Located Patient { get; init; }
    public required IReadOnlyList<(string Label, string Value)> Demographics { get; init; }
    public required IReadOnlyList<ChartRow> Rows { get; init; }
    public required IReadOnlyList<Series> Series { get; init; }

    public IEnumerable<ChartRow> Section(string name) => Rows.Where(r => r.Section == name);

    /// <summary>Everything, oldest first.</summary>
    public IEnumerable<ChartRow> Timeline => Rows.Where(r => r.When != null).OrderBy(r => r.When);

    public static readonly string[] Sections = ["Problems", "Allergies", "Medications", "Immunizations", "Encounters", "Procedures", "Reports", "Results", "Care", "Other"];
}

/// <summary>Builds patients' charts and timelines from every open file, matching resources to a patient by their subject or patient reference.</summary>
public static class Chart
{
    public static List<PatientSeen> Patients(FhirLibrary lib)
    {
        var all = lib.All.ToList();
        return all.Where(l => l.Resource.Type == "Patient")
            .Select(p => new PatientSeen(p, FhirDescriptions.Caption(p.Resource), Mrn(p.Resource), all.Count(o => About(lib, o, p))))
            .ToList();
    }

    /// <summary>A Patient's medical record number (an identifier typed MR), or its first identifier, or its id.</summary>
    public static string Mrn(FhirResource p)
    {
        var ids = (p.Json["identifier"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var mr = ids.FirstOrDefault(i => i["type"]?["coding"] is JsonArray c && c.OfType<JsonObject>().Any(x => (string?)x["code"] == "MR")) ?? ids.FirstOrDefault();
        return (string?)mr?["value"] ?? p.Id ?? "";
    }

    /// <summary>Whether a resource is about a patient: its subject, patient or beneficiary refers to them.</summary>
    public static bool About(FhirLibrary lib, Located item, Located patient)
    {
        if (item.Resource == patient.Resource) return false;
        foreach (var key in new[] { "subject", "patient", "beneficiary" })
            if (item.Resource.Json[key] is JsonObject r && (string?)r["reference"] is { } reference)
            {
                if (lib.Resolve(reference, item.Resource)?.Resource == patient.Resource) return true;
                if (patient.Resource.Id != null && (reference == patient.Resource.Reference || reference.EndsWith("/" + patient.Resource.Reference, StringComparison.Ordinal))) return true;
            }
        return false;
    }

    public static PatientChart Build(FhirLibrary lib, Located patient)
    {
        var p = patient.Resource.Json;
        var demo = new List<(string, string)> { ("Name", FhirDescriptions.Caption(patient.Resource)), ("MRN", Mrn(patient.Resource)) };
        if ((string?)p["gender"] is { } g) demo.Add(("Gender", g));
        if ((string?)p["birthDate"] is { } b)
        {
            var age = DateTime.TryParse(b, CultureInfo.InvariantCulture, DateTimeStyles.None, out var born) ? $" (age {Age(born)})" : "";
            demo.Add(("Born", b + age));
        }
        if (p["deceasedDateTime"] is JsonValue died) demo.Add(("Died", died.ToString()));
        else if (p["deceasedBoolean"] is JsonValue dead && dead.GetValue<bool>()) demo.Add(("Died", "yes"));
        if ((p["address"] as JsonArray)?.FirstOrDefault() is JsonObject a)
            demo.Add(("Address", string.Join(", ", ((a["line"] as JsonArray)?.Select(x => (string?)x) ?? []).Append((string?)a["city"]).Append((string?)a["state"]).Append((string?)a["postalCode"]).Where(x => !string.IsNullOrEmpty(x)))));
        foreach (var t in (p["telecom"] as JsonArray)?.OfType<JsonObject>().Take(2) ?? [])
            demo.Add(((string?)t["system"] ?? "contact", (string?)t["value"] ?? ""));
        if (p["generalPractitioner"] is JsonArray gp && gp.FirstOrDefault() is JsonObject first)
            demo.Add(("Practitioner", lib.Resolve((string?)first["reference"], patient.Resource)?.Label ?? (string?)first["display"] ?? (string?)first["reference"] ?? ""));

        var rows = new List<ChartRow>();
        var points = new List<(string Code, string Name, string Unit, string Category, SeriesPoint Point, decimal? Low, decimal? High)>();
        foreach (var item in lib.All.Where(o => About(lib, o, patient)))
        {
            var r = item.Resource.Json;
            var (when, whenText) = When(item.Resource);
            var status = (string?)r["clinicalStatus"]?["coding"]?[0]?["code"] ?? (string?)r["status"] ?? "";
            string section, what, detail = "";
            var abnormal = false;
            switch (item.Resource.Type)
            {
                case "Condition":
                    section = "Problems";
                    what = Text(r["code"]);
                    detail = Text(r["severity"]);
                    break;
                case "AllergyIntolerance":
                    section = "Allergies";
                    what = Text(r["code"]);
                    detail = string.Join("; ", (r["reaction"] as JsonArray)?.OfType<JsonObject>().SelectMany(x => (x["manifestation"] as JsonArray)?.Select(Text) ?? []) ?? []);
                    abnormal = (string?)r["criticality"] == "high";
                    break;
                case "MedicationRequest" or "MedicationStatement" or "MedicationAdministration" or "MedicationDispense":
                    section = "Medications";
                    what = Text(r["medicationCodeableConcept"]) is { Length: > 0 } m ? m : lib.Resolve((string?)r["medicationReference"]?["reference"], item.Resource)?.Label ?? (string?)r["medicationReference"]?["display"] ?? "";
                    detail = (r["dosageInstruction"] as JsonArray ?? r["dosage"] as JsonArray)?.OfType<JsonObject>().Select(d => (string?)d["text"]).FirstOrDefault(x => x != null) ?? "";
                    break;
                case "Immunization":
                    section = "Immunizations";
                    what = Text(r["vaccineCode"]);
                    detail = (string?)r["lotNumber"] is { } lot ? "lot " + lot : "";
                    break;
                case "Encounter":
                    section = "Encounters";
                    what = string.Join(" ", new[] { (string?)r["class"]?["display"] ?? (string?)r["class"]?["code"], (r["type"] as JsonArray)?.Select(Text).FirstOrDefault() }.Where(x => !string.IsNullOrEmpty(x)));
                    detail = (r["reasonCode"] as JsonArray)?.Select(Text).FirstOrDefault() ?? "";
                    if (r["period"]?["end"] is JsonValue end) detail = (detail.Length > 0 ? detail + "; " : "") + "until " + end;
                    break;
                case "Procedure":
                    section = "Procedures";
                    what = Text(r["code"]);
                    break;
                case "DiagnosticReport":
                    section = "Reports";
                    what = Text(r["code"]);
                    detail = (string?)r["conclusion"] ?? $"{(r["result"] as JsonArray)?.Count ?? 0} results";
                    break;
                case "Observation":
                {
                    section = "Results";
                    what = Text(r["code"]);
                    detail = FhirDescriptions.ValueText(r);
                    abnormal = Abnormal(r);
                    if (r["valueQuantity"] is JsonObject q && q["value"] is JsonValue v && v.TryGetValue<decimal>(out var value) && when != null)
                    {
                        var coding = (r["code"]?["coding"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
                        var range = (r["referenceRange"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
                        points.Add(((string?)coding?["code"] ?? what, what, (string?)q["unit"] ?? (string?)q["code"] ?? "", Category(r),
                            new SeriesPoint(when.Value, value, detail, abnormal, item), Dec(range?["low"]?["value"]), Dec(range?["high"]?["value"])));
                    }
                    break;
                }
                case "CarePlan" or "CareTeam" or "Goal" or "ServiceRequest" or "Appointment":
                    section = "Care";
                    var careWhat = Text(r["code"]) is { Length: > 0 } c ? c : (string?)r["title"] ?? (string?)r["description"] ?? Text((r["category"] as JsonArray)?.FirstOrDefault());
                    what = $"{item.Resource.Type}: {careWhat}";
                    break;
                default:
                    section = "Other";
                    what = $"{item.Resource.Type}: {FhirDescriptions.Caption(item.Resource)}";
                    break;
            }
            rows.Add(new ChartRow(section, when, whenText, what, detail, status, abnormal, item));
        }
        var series = points.GroupBy(x => (x.Code, x.Unit))
            .Select(gp => new Series(gp.Key.Code, gp.First().Name, gp.Key.Unit, gp.First().Category, gp.Select(x => x.Point).OrderBy(x => x.When).ToList(),
                gp.Select(x => x.Low).FirstOrDefault(x => x != null), gp.Select(x => x.High).FirstOrDefault(x => x != null)))
            .OrderBy(s => s.Category == "vital-signs" ? 0 : s.Category == "laboratory" ? 1 : 2).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PatientChart
        {
            Patient = patient,
            Demographics = demo,
            Rows = rows.OrderBy(r => Array.IndexOf(PatientChart.Sections, r.Section)).ThenByDescending(r => r.When ?? DateTime.MinValue).ToList(),
            Series = series,
        };
    }

    private static int Age(DateTime born)
    {
        var today = DateTime.Today;
        var age = today.Year - born.Year;
        if (born.Date > today.AddYears(-age)) age--;
        return age;
    }

    private static decimal? Dec(JsonNode? n) => n is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : null;

    private static string Category(JsonObject r) =>
        (r["category"] as JsonArray)?.OfType<JsonObject>().SelectMany(c => (c["coding"] as JsonArray)?.OfType<JsonObject>() ?? []).Select(c => (string?)c["code"]).FirstOrDefault(x => x != null) ?? "";

    /// <summary>Whether an observation is abnormal: its interpretation says so (H, L, A, critical…), or its value is outside its reference range.</summary>
    public static bool Abnormal(JsonObject r)
    {
        var flags = (r["interpretation"] as JsonArray)?.OfType<JsonObject>().SelectMany(i => (i["coding"] as JsonArray)?.OfType<JsonObject>() ?? []).Select(c => (string?)c["code"]).ToList() ?? [];
        if (flags.Any(f => f is "H" or "L" or "HH" or "LL" or "A" or "AA" or "HU" or "LU" or ">" or "<" or "POS" or "R")) return true;
        if (r["valueQuantity"]?["value"] is JsonValue v && v.TryGetValue<decimal>(out var value) && (r["referenceRange"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault() is { } range)
        {
            if (Dec(range["low"]?["value"]) is { } lo && value < lo) return true;
            if (Dec(range["high"]?["value"]) is { } hi && value > hi) return true;
        }
        return false;
    }

    /// <summary>When a resource happened: its effective, onset, performed, period, occurrence, authored or recorded time.</summary>
    public static (DateTime? When, string Text) When(FhirResource r)
    {
        var j = r.Json;
        foreach (var key in new[] { "effectiveDateTime", "effectiveInstant", "onsetDateTime", "performedDateTime", "occurrenceDateTime", "authoredOn", "issued", "recordedDate", "dateAsserted", "date", "created", "start", "sent" })
            if (j[key] is JsonValue v && Parse(v.ToString()) is { } d) return (d, v.ToString());
        foreach (var key in new[] { "effectivePeriod", "performedPeriod", "period", "onsetPeriod", "billablePeriod" })
            if (j[key]?["start"] is JsonValue v && Parse(v.ToString()) is { } d) return (d, v.ToString());
        if (r.Type == "Patient" && j["birthDate"] is JsonValue birth && Parse(birth.ToString()) is { } born) return (born, birth.ToString());
        return (null, "");
    }

    /// <summary>When a FHIR date or dateTime is, on the clock as it was written (09:10-08:00 is 09:10), for showing and ordering a chart.</summary>
    private static DateTime? Parse(string s) =>
        s.Length > 10 && s[10] == 'T' && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.DateTime : Search.Range(s)?.Lo;

    private static string Text(JsonNode? cc) => cc is JsonObject o
        ? (string?)o["text"] ?? (o["coding"] as JsonArray)?.OfType<JsonObject>().Select(c => (string?)c["display"] ?? (string?)c["code"]).FirstOrDefault(x => x != null) ?? ""
        : "";
}
