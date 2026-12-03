using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core.Definitions;

namespace AVAFHIRExplorer.Core.Fhir;

/// <summary>
/// What resources and elements are, in words: the R4 definitions' descriptions, and a short caption for a resource
/// (a patient's name, an observation's test and value) for lists and labels.
/// </summary>
public static class FhirDescriptions
{
    /// <summary>A resource type's description, its first sentence ("Demographics and other administrative information about an individual…").</summary>
    public static string? Resource(string type) => R4.Type(type)?.Description is { Length: > 0 } d ? First(d) : null;

    private static string First(string s)
    {
        var dot = s.IndexOf(". ", StringComparison.Ordinal);
        return dot > 0 ? s[..(dot + 1)] : s;
    }

    private static string? Text(JsonNode? cc) => cc is JsonObject o
        ? (string?)o["text"] ?? (o["coding"] as JsonArray)?.OfType<JsonObject>().Select(c => (string?)c["display"] ?? (string?)c["code"]).FirstOrDefault(x => x != null)
        : null;

    /// <summary>A short caption for a resource: a person's name, a test and its value, a condition, a medication.</summary>
    public static string Caption(FhirResource r)
    {
        var j = r.Json;
        switch (r.Type)
        {
            case "Patient" or "Practitioner" or "RelatedPerson" or "Person":
                var name = j["name"] is JsonArray names ? names.FirstOrDefault() as JsonObject : j["name"] as JsonObject;
                if (name == null) return "";
                var given = name["given"] is JsonArray g ? string.Join(" ", g.Select(x => (string?)x)) : "";
                return ((string?)name["text"] ?? $"{(string?)name["family"]}, {given}").Trim(' ', ',');
            case "Observation":
                return $"{Text(j["code"])} {ValueText(j)}".Trim();
            case "Bundle":
                return $"{(string?)j["type"]} of {(j["entry"] as JsonArray)?.Count ?? 0}";
            case "Organization" or "Location":
                return (string?)j["name"] ?? "";
            case "Encounter":
                return (j["class"] as JsonObject)?["code"]?.ToString() ?? "";
            case "Immunization":
                return Text(j["vaccineCode"]) ?? "";
            case "MedicationRequest" or "MedicationStatement" or "MedicationAdministration" or "MedicationDispense":
                return Text(j["medicationCodeableConcept"]) ?? (string?)j["medicationReference"]?["display"] ?? "";
            case "AllergyIntolerance" or "Condition" or "Procedure" or "DiagnosticReport":
                return Text(j["code"]) ?? "";
            case "Medication":
                return Text(j["code"]) ?? "";
            case "Claim" or "ExplanationOfBenefit" or "Coverage":
                return Text(j["type"]) ?? "";
            default:
                return Text(j["code"]) ?? Text(j["type"] is JsonArray ta ? ta.FirstOrDefault() : j["type"]) ?? "";
        }
    }

    /// <summary>An observation's (or component's) value in words: "13.2 g/dL", "Positive", "120/80".</summary>
    public static string ValueText(JsonNode? j)
    {
        if (j is not JsonObject o) return "";
        if (o["valueQuantity"] is JsonObject q) return $"{q["value"]} {(string?)q["unit"] ?? (string?)q["code"]}".Trim();
        if (Text(o["valueCodeableConcept"]) is { } c) return c;
        foreach (var k in new[] { "valueString", "valueBoolean", "valueInteger", "valueDateTime", "valueTime" })
            if (o[k] is JsonValue v) return v.ToString();
        if (o["valueRange"] is JsonObject r) return $"{r["low"]?["value"]}–{r["high"]?["value"]} {(string?)r["low"]?["unit"]}".Trim();
        if (o["component"] is JsonArray comps && comps.Count > 0)
            return string.Join("/", comps.OfType<JsonObject>().Select(x => x["valueQuantity"]?["value"]?.ToString() ?? "?")) +
                   (comps.OfType<JsonObject>().FirstOrDefault()?["valueQuantity"]?["unit"] is { } u ? " " + u : "");
        return "";
    }
}
