using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace AVAFHIRExplorer.Mcp;

/// <summary>
/// Saved recipes, served as MCP prompts: short step-by-step plans for what agents are often asked to do with FHIR
/// data, written with the real tool names and arguments. Each step that calls a tool shows the call on a line of
/// its own, "→ tool {arguments}", so an agent can follow it as it is or adapt it to its own files (the tests run every
/// recipe through the server, call by call, on the samples, de-identified, so a recipe that stops working fails the
/// build). The defaults name the sample files in samples/.
/// </summary>
[McpServerPromptType]
public static class Recipes
{
    /// <summary>The marker that starts a step's tool call in a recipe's text.</summary>
    public const string CallMarker = "→ ";

    [McpServerPrompt(Name = "patient_story", Title = "A patient's story")]
    [Description("Tells a patient's story from every file: who they are, their problems, medications and allergies, what happened when, and how their results have moved.")]
    public static string PatientStory(
        [Description("The patient: Patient/id, MRN or name, as list_patients gives them (default: the one the files say most about).")] string? patient = null)
    {
        object who = string.IsNullOrWhiteSpace(patient) ? new { } : new { patient = patient.Trim() };
        var r = new Recipe($"Tell the story of {(string.IsNullOrWhiteSpace(patient) ? "the patient the files say most about" : patient.Trim())} across all the files.");
        r.Step("Find the patient, and which files are about them.", "list_patients", new { });
        r.Step("Read their chart: demographics, problems, medications, allergies, immunizations, encounters, and results as trends.", "patient_chart", who);
        r.Step("Put the events in order.", "patient_timeline", who);
        r.Step("Look at the latest lab report's results.", "search", new { query = "DiagnosticReport?_include=DiagnosticReport:result&_sort=-date&_count=1" });
        return r.Text("Write it as a short clinical summary: who, the active problems and what's being done about them, how the key results (HbA1c, blood pressure, weight) have changed and whether they're at goal, allergies to watch, and what's due. Say the names, numbers and dates are stand-ins if the answers said deidentified.");
    }

    [McpServerPrompt(Name = "validate_file", Title = "Validate a FHIR file")]
    [Description("Validates a file against the R4 definitions and explains each problem: what the element is, what's allowed, and how to fix it.")]
    public static string ValidateFile(
        [Description("The file (default \"invalid-bundle.json\").")] string? file = null)
    {
        var f = Or(file, "invalid-bundle.json");
        var r = new Recipe($"Validate {f} and explain how to fix it.");
        r.Step("What the file holds.", "list_resources", new { file = f });
        r.Step("Its problems: errors first.", "validate", new { file = f });
        r.Step("For a problem with a code, look at what the element allows (here, Patient.gender).", "describe_element", new { path = "Patient.gender" });
        r.Step("For a broken invariant, read the type's rules (here, Observation's obs-6).", "describe_type", new { type = "Observation" });
        r.Step("Check what its references point to.", "find_broken_references", new { files = new[] { f } });
        return r.Text("List the problems grouped by resource, each with the fix in a line (the right code, the array that's needed, the element to remove). Errors first, then warnings.");
    }

    [McpServerPrompt(Name = "lab_trend", Title = "A lab result over time")]
    [Description("Follows one test (HbA1c by default) over time for the patients in the files: the values, the trend, and how many are out of range.")]
    public static string LabTrend(
        [Description("The test's LOINC code (default \"4548-4\", HbA1c).")] string? code = null)
    {
        var c = Or(code, "4548-4");
        var r = new Recipe($"Follow test {c} over time.");
        r.Step("Every result for the test, oldest first.", "search", new { query = $"Observation?code=http://loinc.org|{c}&_sort=date" });
        r.Step("The values themselves, with FHIRPath.", "fhirpath", new { expression = $"Observation.where(code.coding.code = '{c}').select(effective.toString() & ' ' & value.value.toString())", file = "patient-everything.json" });
        r.Step("The ones above the top of their reference range.", "fhirpath", new { expression = "Observation.where(value.value > referenceRange.high.value).id", file = "patient-everything.json" });
        r.Step("Keep the series as a spreadsheet.", "export", new { what = "search", query = $"Observation?code=http://loinc.org|{c}&_sort=date", output = $"exports/test-{c}.xlsx" });
        return r.Text("Say how the values have moved (first to latest, the change), how many were out of range, and where the spreadsheet is.");
    }

    [McpServerPrompt(Name = "prepare_transaction", Title = "Make a transaction to load a patient")]
    [Description("Gathers a patient and everything about them into a transaction Bundle ready to send to a server, and checks it.")]
    public static string PrepareTransaction(
        [Description("The file the patient is in (default \"patient-everything.json\").")] string? file = null,
        [Description("The patient's id as list_patients gives it (default: every patient in the file).")] string? patient_id = null)
    {
        var f = Or(file, "patient-everything.json");
        var query = $"Patient?{(string.IsNullOrWhiteSpace(patient_id) ? "" : $"_id={patient_id.Trim()}&")}_revinclude=Observation:subject&_revinclude=Condition:subject&_revinclude=Encounter:subject";
        var output = $"bundles/transaction-{Path.GetFileNameWithoutExtension(f)}.json";
        var r = new Recipe($"Make a transaction Bundle of the patient in {f} and their records.");
        r.Step("What's about them, found by search.", "search", new { query, files = new[] { f } });
        r.Step("Put them in a transaction (PUT for each, as they have ids).", "make_bundle", new { files = new[] { f }, output, type = "transaction", query });
        r.Step("Check the Bundle.", "validate", new { file = output });
        r.Step("And that its references hold together.", "find_broken_references", new { files = new[] { output } });
        return r.Text("Say where the Bundle is, how many entries of each type it has, and whether it validates; mention any references to resources it doesn't include (practitioners, organizations) that the server will need already.");
    }

    [McpServerPrompt(Name = "deidentified_extract", Title = "A de-identified extract")]
    [Description("Makes a de-identified copy of a file to share, and checks it still reads and validates as the original does.")]
    public static string DeidentifiedExtract(
        [Description("The file (default \"patient-everything.json\").")] string? file = null,
        [Description("The copy to write (default \"deidentified/<file>\").")] string? output = null)
    {
        var f = Or(file, "patient-everything.json");
        var o = Or(output, "deidentified/" + Path.GetFileName(f));
        var r = new Recipe($"Make a de-identified copy of {f}.");
        r.Step("Write the copy.", "deidentify_file", new { file = f, output = o });
        r.Step("Check it still holds the same resources.", "list_resources", new { file = o });
        r.Step("And still validates as the original does.", "validate", new { file = o });
        r.Step("Read its patient.", "get_resource", new { file = o, resource = "Patient" });
        return r.Text("Say where the copy is, what was replaced (from deidentify_file's answer), that dates moved back the same number of days per patient, and that extensions and codes with local meanings should be checked by eye before sharing.");
    }

    [McpServerPrompt(Name = "explore_with_fhirpath", Title = "Ask questions with FHIRPath")]
    [Description("Answers questions about a file with FHIRPath: who, which codes, which values, what refers to what.")]
    public static string ExploreWithFhirPath(
        [Description("The file (default \"patient-everything.json\").")] string? file = null)
    {
        var f = Or(file, "patient-everything.json");
        var r = new Recipe($"Explore {f} with FHIRPath.");
        r.Step("Every resource type in it, once.", "fhirpath", new { expression = "resourceType", file = f });
        r.Step("The patient's official name.", "fhirpath", new { expression = "Patient.name.where(use = 'official').select(given.first() & ' ' & family)", file = f });
        r.Step("Active conditions' codes.", "fhirpath", new { expression = "Condition.where(clinicalStatus.coding.code = 'active').code.coding.display", file = f });
        r.Step("Blood pressures over 140 systolic.", "fhirpath", new { expression = "Observation.where(component.where(code.coding.code = '8480-6').value.value > 140).effective", file = f });
        r.Step("Following a reference: each report's results' values.", "fhirpath", new { expression = "DiagnosticReport.result.resolve().select(code.text & ': ' & value.value.toString())", file = f });
        return r.Text("Answer the person's question from these results, quoting the expressions so they can run them themselves in the window's FHIRPath tab.");
    }

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private sealed class Recipe(string intro)
    {
        private readonly StringBuilder _text = new(intro + "\n\nFollow these steps in order. A line starting with \"" + CallMarker.Trim() + "\" is one tool call, with its arguments as JSON. If a step fails, read the error, fix the cause and carry on. File names in these calls are the samples': use the working folder's own (list_files shows them).\n");
        private int _number;

        public void Step(string? says, string tool, object args)
        {
            _number++;
            _text.Append('\n').Append(_number).Append('.').Append(says != null ? " " : "");
            if (says != null) _text.Append(says);
            _text.Append("\n   ");
            _text.Append(CallMarker).Append(tool).Append(' ').Append(JsonSerializer.Serialize(args, Json.Options));
        }

        public string Text(string closing) => _text.Append("\n\n").Append(closing).ToString();
    }
}
