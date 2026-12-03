using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer.Tests;

/// <summary>De-identifying FHIR: what is replaced, what stays, consistency, dates, the command line.</summary>
public sealed class DeidentifierTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly DateOnly Today = new(2026, 11, 23);

    private static Deidentifier Make() => new(Key, Today);

    [Fact]
    public void The_same_value_gets_the_same_stand_in_in_every_file_and_ids_stay_valid()
    {
        var d = Make();
        var a = FhirDocument.Parse(d.Apply(Samples.Text("patient-everything.json")).Text);
        var b = FhirDocument.Parse(d.Apply(Samples.Text("observations.ndjson")).Text);
        Assert.Equal(FhirFormat.Ndjson, b.Format);
        var patient = a.Resources.First(r => r.Type == "Patient");
        Assert.NotEqual("pat-771030", patient.Id);
        Assert.Matches(Formats.Id, patient.Id!);
        // The NDJSON's observations of the same patient point at the same stand-in id.
        Assert.Contains(b.Resources, r => (string?)r.Json["subject"]!["reference"] == "Patient/" + patient.Id);
        // Every reference in the de-identified Bundle still resolves within it.
        foreach (var r in a.Resources)
            foreach (var (_, reference) in References.Of(r.Json, r.Type))
                if (reference.StartsWith("Patient/", StringComparison.Ordinal) || reference.StartsWith("Encounter/", StringComparison.Ordinal))
                    Assert.NotNull(a.Resolve(reference));
        // And it's still valid.
        Assert.DoesNotContain(Validator.Check(FhirFile.Parse(d.Apply(Samples.Text("patient-everything.json")).Text, "x.json")), p => p.Severity == Severity.Error);
    }

    [Fact]
    public void Dates_move_by_the_same_days_for_one_patient_so_intervals_hold()
    {
        var d = Make();
        var doc = FhirDocument.Parse(d.Apply(Samples.Text("patient-everything.json")).Text);
        DateTime When(string id) => DateTime.Parse((string)doc.Resources.First(r => r.Json["effectiveDateTime"] != null && r.Number == Number(id)).Json["effectiveDateTime"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var original = FhirDocument.Parse(Samples.Text("patient-everything.json"));
        int Number(string id) => original.Resources.First(r => r.Id == id).Number;
        DateTime Was(string id) => DateTime.Parse((string)original.Resources.First(r => r.Id == id).Json["effectiveDateTime"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var shift = (When("obs-a1c-001") - Was("obs-a1c-001")).Days;
        Assert.InRange(shift, -180, -30);
        Assert.Equal(When("obs-a1c-002") - When("obs-a1c-001"), Was("obs-a1c-002") - Was("obs-a1c-001"));
        Assert.Equal(d.ShiftDays("MRN771030"), shift);
    }

    [Fact]
    public void Fhir_people_identifiers_dates_and_narrative_are_replaced_and_references_still_resolve()
    {
        var d = Make();
        var doc = FhirDocument.Parse(d.Apply(Samples.Text("admission-bundle.json")).Text);
        var patient = doc.Resources.First(r => r.Type == "Patient").Json;
        var json = doc.Root.ToJsonString();
        foreach (var real in new[] { "Quillfeather", "Rosalind", "MRN204517", "999-41-2763", "555-0142", "rquill", "Thistlewood", "Fernbrook\"", "1958-09-14", "2026-03-02", "pat-204517", "6f1c2a7e-3b8d-4c11-9a52-1d2e3f405a01", "Cornelius", "XQH448210337" })
            Assert.DoesNotContain(real, json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ANYTOWN", (string?)patient["address"]![0]!["city"]);
        Assert.Equal("60600", (string?)patient["address"]![0]!["postalCode"]);
        Assert.Contains("Narrative removed", (string?)patient["text"]!["div"]);
        Assert.Equal("NOTE REMOVED", (string?)doc.Resources.First(r => r.Id != null && r.Json["note"] != null).Json["note"]![0]!["text"]);
        // References still lead to the right resources.
        var encounter = doc.Resources.First(r => r.Type == "Encounter");
        Assert.Equal("Patient", doc.Resolve((string?)encounter.Json["subject"]!["reference"])!.Type);
        Assert.Equal("PATIENT", (string?)encounter.Json["subject"]!["display"]);
        // Practitioners and organisations stay.
        Assert.Contains("Hargreave", json);
        Assert.Contains("Fernbrook General Hospital", json);
        // Values and codes stay.
        Assert.Contains("\"718-7\"", json);
        var claim = FhirDocument.Parse(d.Apply(Samples.Text("claim-bundle.json")).Text);
        Assert.Equal("Patient", claim.Resolve((string?)claim.Resources.First(r => r.Type == "Claim").Json["patient"]!["reference"])!.Type);
        Assert.DoesNotContain("Bramblewood", claim.Root.ToJsonString());
        var xml = FhirDocument.Parse(d.Apply(Samples.Text("patient.xml")).Text);
        Assert.DoesNotContain("Vantongeren", xml.Root.ToJsonString());
        Assert.DoesNotContain("1992-07-05", xml.Root.ToJsonString());
    }

    [Fact]
    public void Fhir_dates_move_with_their_patient()
    {
        var d = Make();
        var doc = FhirDocument.Parse(d.Apply(Samples.Text("admission-bundle.json")).Text);
        var encounter = doc.Resources.First(r => r.Type == "Encounter").Json;
        var start = DateTime.Parse((string)encounter["period"]!["start"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var original = DateTime.Parse("2026-03-02T07:45:00-06:00", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(d.ShiftDays("MRN204517"), (start - original).Days);
    }

    [Fact]
    public void The_command_line_writes_copies_and_never_writes_over_a_file()
    {
        var root = Directory.CreateTempSubdirectory("fhir-deid-").FullName;
        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(0, DeidentifyCommand.Run(["--deidentify", Samples.Folder, Path.Combine(root, "out")], output, errors, Make()));
        Assert.True(File.Exists(Path.Combine(root, "out", "patient-everything.json")));
        Assert.True(File.Exists(Path.Combine(root, "out", "admission-bundle.json")));
        Assert.DoesNotContain("Quillfeather", File.ReadAllText(Path.Combine(root, "out", "admission-bundle.json")));
        Assert.DoesNotContain("Brightwater", File.ReadAllText(Path.Combine(root, "out", "observations.ndjson")) + File.ReadAllText(Path.Combine(root, "out", "patient-everything.json")));
        Assert.Contains("names", output.ToString());
        // Again: every file exists, so nothing is written.
        var before = File.ReadAllText(Path.Combine(root, "out", "patient-everything.json"));
        Assert.Equal(1, DeidentifyCommand.Run(["--deidentify", Samples.Folder, Path.Combine(root, "out")], new StringWriter(), errors, new Deidentifier()));
        Assert.Equal(before, File.ReadAllText(Path.Combine(root, "out", "patient-everything.json")));
        Assert.Contains("left it alone", errors.ToString());
        Assert.Equal(2, DeidentifyCommand.Run(["--deidentify", "nowhere-at-all", "x"], new StringWriter(), new StringWriter()));
        Assert.True(DeidentifyCommand.Wanted(["--deidentify", "a", "b"]));
        Assert.False(DeidentifyCommand.Wanted(["--deidentify"]));
    }
}
