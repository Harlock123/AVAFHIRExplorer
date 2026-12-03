using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Threading;
using AVAFHIRExplorer.Agents;
using AVAFHIRExplorer.Agents.Chat;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Mcp;
using ModelContextProtocol.Server;
using static AVAFHIRExplorer.Tests.Agents.FakeModelServer;

namespace AVAFHIRExplorer.Tests.Agents;

/// <summary>
/// Before any test runs: the AI side's settings, keys, token and saved chats go to a temporary folder, so no test
/// reads or writes the person's own (and none ever finds a real API key).
/// </summary>
internal static class SettingsIsolation
{
    [ModuleInitializer]
    internal static void Isolate() =>
        AgentSettings.FolderOverride = Directory.CreateTempSubdirectory("avafhirexplorer-agents-").FullName;
}

internal sealed class AvaloniaThread : IUiThread
{
    public Task<T> InvokeAsync<T>(Func<Task<T>> work) => Dispatcher.UIThread.InvokeAsync(work);
}

/// <summary>
/// The MCP server and the AI Chat, driven as agents drive them: through an in-process MCP client over the real server,
/// on Avalonia's headless platform, on a copy of the samples. De-identified unless a test says otherwise, as agents
/// are by default. The chat's models are scripted fakes of both APIs; no real model or key is ever used.
/// </summary>
public sealed class AgentTests
{
    /// <summary>Every tool the server offers. A new tool goes here, with descriptions on it and its arguments.</summary>
    internal static readonly string[] ToolNames =
    [
        "list_files", "list_resources", "get_resource", "search", "fhirpath", "validate", "list_patients", "patient_chart",
        "patient_timeline", "references", "find_broken_references", "describe_type", "describe_element",
        "list_search_parameters", "server_info", "server_search", "render_view", "get_view", "show_in_view", "convert_file",
        "make_bundle", "split_bundle", "deidentify_file", "export", "batch", "get_recording", "save_steps", "run_steps",
        "checkpoint", "diff", "render_checkpoint", "restore_checkpoint",
    ];

    /// <summary>A key for tests, so stand-ins are the same from run to run.</summary>
    internal static readonly byte[] Key = Enumerable.Range(7, 32).Select(i => (byte)i).ToArray();

    /// <summary>A server on a copy of the samples, with no window round it.</summary>
    internal sealed class Rig : IDisposable
    {
        private readonly Window _window;

        public HeadlessDesk Desk { get; }
        public string Root { get; } = Samples.Copy();
        public McpToolBridge Bridge { get; }
        public HeadlessSession Session => (HeadlessSession)Desk.Session;

        public CoreTests.FakeServer Fake { get; } = new();

        public Rig(bool real = false)
        {
            Desk = new HeadlessDesk(null, real, new Core.Server.FhirClient("https://fake.example/fhir", null, Fake));
            var stage = new Panel();
            _window = new Window { Width = 20, Height = 20, Content = stage };
            _window.Show();
            Bridge = Wait(McpToolBridge.StartAsync(new ExplorerHost(new AvaloniaThread(), Desk, new ViewPainter(stage), Root, new Deidentifier(Key))));
        }

        public ToolOutcome Call(string tool, object? args = null) =>
            Wait(Bridge.CallAsync(tool, JsonSerializer.SerializeToElement(args ?? new { }).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));

        public JsonElement Ok(string tool, object? args = null)
        {
            var o = Call(tool, args);
            Assert.False(o.IsError, $"{tool} failed: {o.Text}");
            return o.Text.StartsWith('{') ? JsonDocument.Parse(o.Text).RootElement.Clone() : default;
        }

        public string Error(string tool, object? args = null)
        {
            var o = Call(tool, args);
            Assert.True(o.IsError, $"{tool} should have failed: {o.Text}");
            return o.Text;
        }

        public void Dispose()
        {
            Wait(Bridge.DisposeAsync().AsTask().ContinueWith(_ => true));
            _window.Close();
        }
    }

    internal static T Wait<T>(Task<T> task, int seconds = 20)
    {
        for (var i = 0; i < seconds * 500 && !task.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        Assert.True(task.IsCompleted, "It didn't finish in time.");
        Dispatcher.UIThread.RunJobs();
        return task.GetAwaiter().GetResult();
    }

    private static void WithRig(Action<Rig> test, bool real = false) => HeadlessApp.Run(() =>
    {
        using var rig = new Rig(real);
        test(rig);
    });

    private static IEnumerable<string> Strings(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!);

    // ───────────────────────────── the tools ─────────────────────────────

    [Fact]
    public void The_tools_are_the_ones_listed_and_each_says_what_it_and_its_arguments_are() => WithRig(rig =>
    {
        var tools = Wait(rig.Bridge.ListToolsAsync());
        Assert.Equal(ToolNames.Order(), tools.Select(t => t.Name).Order());
        foreach (var t in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Description), $"{t.Name} has no description");
            if (t.InputSchema.TryGetProperty("properties", out var props))
                foreach (var p in props.EnumerateObject())
                {
                    Assert.True(p.Value.TryGetProperty("description", out _), $"{t.Name}.{p.Name} has no description");
                    Assert.Matches("^[a-z][a-z0-9_]*$", p.Name);
                }
        }
        foreach (var name in ChatTools.Core) Assert.Contains(name, ToolNames);
        // Only these change anything: the view, or new files in the working folder.
        var changing = tools.Where(t => t.Annotations?.ReadOnlyHint != true).Select(t => t.Name).Order();
        Assert.Equal(["batch", "checkpoint", "convert_file", "deidentify_file", "export", "make_bundle", "restore_checkpoint", "run_steps", "save_steps", "server_search", "show_in_view", "split_bundle"], changing);
        Assert.All(tools, t => Assert.NotEqual(true, t.Annotations?.DestructiveHint));
        Assert.Equal(["server_info", "server_search"], tools.Where(t => t.Annotations?.OpenWorldHint == true).Select(t => t.Name).Order());
    });

    [Fact]
    public void Files_and_their_resources_are_listed_and_read() => WithRig(rig =>
    {
        var files = rig.Ok("list_files");
        Assert.True(files.GetProperty("deidentified").GetBoolean());
        var list = files.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(Samples.All.Count, list.Count);
        var nd = list.First(f => f.GetProperty("file").GetString() == "observations.ndjson");
        Assert.Equal("NDJSON", nd.GetProperty("format").GetString());
        Assert.Equal("XML", list.First(f => f.GetProperty("file").GetString() == "patient.xml").GetProperty("format").GetString());

        var resources = rig.Ok("list_resources", new { file = "patient-everything.json", type = "Encounter" });
        Assert.Equal(7, resources.GetProperty("count").GetInt32());
        Assert.Equal("searchset", resources.GetProperty("bundle_type").GetString());

        var json = rig.Ok("get_resource", new { file = "patient-everything.json", resource = "Patient" }).GetProperty("json");
        Assert.Equal("Patient", json.GetProperty("resourceType").GetString());
        Assert.NotEqual("Brightwater", json.GetProperty("name")[0].GetProperty("family").GetString());
        var tree = rig.Ok("get_resource", new { file = "patient-everything.json", resource = "DiagnosticReport", detail = "tree" }).GetProperty("tree").GetRawText();
        Assert.Contains("Observation", tree);
        Assert.Contains("There's no file", rig.Error("list_resources", new { file = "nothing.json" }));
        Assert.Contains("Observation/none", rig.Error("get_resource", new { file = "patient-everything.json", resource = "Observation/none" }));
    });

    [Fact]
    public void Search_fhirpath_and_validate_work_across_the_folder() => WithRig(rig =>
    {
        var a1c = rig.Ok("search", new { query = "Observation?code=http://loinc.org|4548-4&_sort=-date" });
        Assert.Equal(7, a1c.GetProperty("matches").GetInt32());
        Assert.Contains("6.8 %", a1c.GetProperty("hits")[0].GetProperty("caption").GetString());
        var chained = rig.Ok("search", new { query = "Encounter?_revinclude=Observation:encounter", files = new[] { "patient-everything.json" } });
        Assert.Equal(7, chained.GetProperty("matches").GetInt32());
        Assert.Equal(35, chained.GetProperty("included").GetInt32());

        var values = rig.Ok("fhirpath", new { expression = "Observation.where(code.coding.code = '4548-4').value.value", file = "patient-everything.json" });
        Assert.Equal(7, values.GetProperty("items").GetInt32());
        var followed = rig.Ok("fhirpath", new { expression = "result.resolve().value.value", file = "patient-everything.json", resource = "DiagnosticReport" });
        Assert.Equal(["6.8", "163"], followed.GetProperty("results")[0].GetProperty("result").EnumerateArray().Select(x => x.GetProperty("value").ToString()));
        Assert.Contains("expected", rig.Error("fhirpath", new { expression = "name.where(", file = "patient.xml" }), StringComparison.OrdinalIgnoreCase);

        var v = rig.Ok("validate", new { file = "invalid-bundle.json" });
        Assert.Equal(13, v.GetProperty("errors").GetInt32());
        Assert.Contains(v.GetProperty("problems").EnumerateArray(), p => p.GetProperty("problem").GetString()!.StartsWith("obs-6", StringComparison.Ordinal));
        Assert.Equal(0, rig.Ok("validate", new { file = "patient-everything.json" }).GetProperty("errors").GetInt32());
    });

    [Fact]
    public void Patients_charts_timelines_references_and_definitions_read_as_a_person_would_tell_them() => WithRig(rig =>
    {
        var patients = rig.Ok("list_patients").GetProperty("patients").EnumerateArray().ToList();
        var main = patients.First(p => p.GetProperty("resources").GetInt32() > 50);
        var who = main.GetProperty("patient").GetString()!;
        var chart = rig.Ok("patient_chart", new { patient = who });
        Assert.Equal(3, chart.GetProperty("problems").GetArrayLength());
        var a1c = chart.GetProperty("results").EnumerateArray().First(r => r.GetProperty("code").GetString() == "4548-4");
        Assert.Equal(7, a1c.GetProperty("values").GetArrayLength());
        Assert.Contains("(abnormal)", a1c.GetProperty("latest").GetString());
        var timeline = rig.Ok("patient_timeline", new { patient = who });
        Assert.True(timeline.GetProperty("count").GetInt32() > 50);
        var dates = timeline.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("when").GetString()!).ToList();
        Assert.Equal(dates.Order(StringComparer.Ordinal), dates);

        var refs = rig.Ok("references", new { file = "patient-everything.json", resource = "DiagnosticReport" });
        Assert.Equal(5, refs.GetProperty("refers_to").GetArrayLength());
        Assert.All(refs.GetProperty("refers_to").EnumerateArray(), r => Assert.Equal(JsonValueKind.String, r.GetProperty("resolves_to").ValueKind));
        var broken = rig.Ok("find_broken_references");
        Assert.Equal(1, broken.GetProperty("count").GetInt32());

        var patient = rig.Ok("describe_type", new { type = "Patient" });
        Assert.Equal("DomainResource", patient.GetProperty("based_on").GetString());
        Assert.Contains(patient.GetProperty("invariants").EnumerateArray(), i => i.GetString()!.StartsWith("pat-1 (on Patient.contact)", StringComparison.Ordinal));
        var gender = rig.Ok("describe_element", new { path = "Patient.gender" });
        Assert.Contains("female: Female", gender.GetProperty("codes").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("Quantity", rig.Ok("describe_element", new { path = "Observation.referenceRange.low" }).GetProperty("type").GetString());
        Assert.Equal("string", rig.Ok("describe_element", new { path = "Patient.name.family" }).GetProperty("type").GetString());
        var ps = rig.Ok("list_search_parameters", new { type = "Observation" }).GetProperty("parameters").EnumerateArray().ToList();
        Assert.Contains(ps, p => p.GetProperty("name").GetString() == "code" && p.GetProperty("expression").GetString() == "Observation.code");
        Assert.Contains("isn't a FHIR R4", rig.Error("describe_type", new { type = "Wombat" }));
    });

    [Fact]
    public void The_connected_server_is_read_with_get_only_and_what_comes_back_can_be_kept() => WithRig(rig =>
    {
        var info = rig.Ok("server_info");
        Assert.Equal("4.0.1", info.GetProperty("fhir_version").GetString());
        var found = rig.Ok("server_search", new { request = "Patient?name=brightwater", pages = 3 });
        Assert.Equal(2, found.GetProperty("pages").GetInt32());
        Assert.Equal(2, found.GetProperty("count").GetInt32());
        var all = rig.Ok("server_search", new { request = "Patient/pat-771030/$everything", save_as = "server/everything.json" });
        Assert.True(all.GetProperty("deidentified").GetBoolean());
        Assert.Equal(55, all.GetProperty("count").GetInt32());
        Assert.DoesNotContain("Brightwater", File.ReadAllText(Path.Combine(rig.Root, "server", "everything.json")));
        Assert.Equal(55, rig.Ok("list_resources", new { file = "server/everything.json" }).GetProperty("count").GetInt32());
        Assert.Contains("No such resource", rig.Error("server_search", new { request = "Patient/nobody" }));
        Assert.Contains("isn't on", rig.Error("server_search", new { request = "https://elsewhere.example/fhir/Patient" }), StringComparison.OrdinalIgnoreCase);
        Assert.All(rig.Fake.Seen, s => Assert.Equal(HttpMethod.Get, s.Method));
    });

    [Fact]
    public void New_files_are_written_inside_the_folder_and_never_over_anything_there() => WithRig(rig =>
    {
        rig.Ok("convert_file", new { file = "patient-everything.json", format = "xml", output = "out/everything.xml" });
        Assert.Equal(55, rig.Ok("list_resources", new { file = "out/everything.xml" }).GetProperty("count").GetInt32());
        rig.Ok("convert_file", new { file = "patient.xml", format = "json", output = "out/patient.json" });
        rig.Ok("convert_file", new { file = "patient-everything.json", format = "ndjson", output = "out/everything.ndjson" });
        Assert.Equal(55, File.ReadAllLines(Path.Combine(rig.Root, "out", "everything.ndjson")).Length);
        Assert.Contains("already", rig.Error("convert_file", new { file = "patient.xml", format = "json", output = "patient-everything.json" }), StringComparison.OrdinalIgnoreCase);

        var made = rig.Ok("make_bundle", new { files = new[] { "patient-everything.json" }, output = "out/tx.json", type = "transaction", query = "Condition" });
        Assert.Equal(3, made.GetProperty("entries").GetInt32());
        Assert.Equal(0, rig.Ok("validate", new { file = "out/tx.json" }).GetProperty("errors").GetInt32());
        var split = rig.Ok("split_bundle", new { file = "admission-bundle.json", folder = "out/split" });
        Assert.Equal(16, split.GetProperty("files").GetArrayLength());
        Assert.Contains("isn't empty", rig.Error("split_bundle", new { file = "admission-bundle.json", folder = "out/split" }));

        rig.Ok("deidentify_file", new { file = "admission-bundle.json", output = "deidentified/admission.json" });
        Assert.DoesNotContain("Quillfeather", File.ReadAllText(Path.Combine(rig.Root, "deidentified", "admission.json")));
        foreach (var (what, output, extra) in new (string, string, object)[]
        {
            ("search", "exports/a1c.xlsx", new { query = "Observation?code=4548-4" }),
            ("chart", "exports/chart.csv", new { }),
            ("results", "exports/results.csv", new { }),
            ("problems", "exports/problems.csv", new { file = "invalid-bundle.json" }),
            ("tree", "exports/tree.xlsx", new { file = "patient-everything.json", resource = "Patient" }),
            ("fhirpath", "exports/values.csv", new { file = "patient-everything.json", query = "Observation.value.value" }),
        })
        {
            var args = JsonSerializer.SerializeToNode(extra)!.AsObject();
            args["what"] = what;
            args["output"] = output;
            var o = rig.Ok("export", args);
            Assert.True(o.GetProperty("rows").GetInt32() > 0, what);
            Assert.True(File.Exists(Path.Combine(rig.Root, output)), what);
        }
    });

    [Fact]
    public void The_view_is_drawn_for_the_agent_and_shown_and_remembered() => WithRig(rig =>
    {
        var picture = rig.Call("render_view", new { file = "patient-everything.json", resource = "DiagnosticReport", path = "code.text" });
        Assert.False(picture.IsError, picture.Text);
        Assert.Single(picture.Images);
        Assert.Contains("highlighted", picture.Text);
        Assert.Contains("has nothing at", rig.Error("render_view", new { file = "patient.xml", path = "wings" }));
        rig.Ok("show_in_view", new { file = "patient.xml", path = "birthDate" });
        var view = rig.Ok("get_view");
        Assert.Equal("patient.xml", view.GetProperty("file").GetString());
        Assert.NotEqual("1992-07-05", view.GetProperty("value").GetString());
        Assert.Equal(Path.Combine(rig.Root, "patient.xml"), rig.Session.View.File);
    });

    [Fact]
    public void Batches_steps_files_and_checkpoints_work() => WithRig(rig =>
    {
        var batch = rig.Ok("batch", new { steps = new object[] { new { tool = "validate", args = new { file = "patient-everything.json" } }, new { tool = "list_resources", args = new { file = "patient.xml" } } } });
        Assert.Equal(2, batch.GetProperty("answers").GetArrayLength());
        Assert.Contains("can't be in a batch", rig.Error("batch", new { steps = new object[] { new { tool = "show_in_view", args = new { file = "patient-everything.json" } } } }));
        Assert.Contains("Step 1 (validate) failed", rig.Error("batch", new { steps = new object[] { new { tool = "validate", args = new { file = "nope.json" } } } }));
        var kept = rig.Ok("batch", new { keep_going = true, steps = new object[] { new { tool = "validate", args = new { file = "nope.json" } }, new { tool = "list_patients" } } });
        Assert.Equal(1, kept.GetProperty("failed").GetInt32());

        rig.Ok("validate", new { file = "invalid-bundle.json" });
        Assert.Equal("validate", rig.Ok("get_recording").GetProperty("steps")[0].GetProperty("tool").GetString());
        rig.Ok("save_steps", new
        {
            path = "steps/check-file",
            steps = new object[] { new { tool = "validate", args = new { file = "${file}" } }, new { tool = "list_resources", args = new { file = "${file}" } } },
            parameters = new { file = "patient-everything.json" },
            description = "Validate a file and list what it holds.",
        });
        Assert.True(File.Exists(Path.Combine(rig.Root, "steps", "check-file.avasteps.json")));
        var again = rig.Ok("run_steps", new { path = "steps/check-file.avasteps.json", values = new { file = "admission-bundle.json" } });
        Assert.Equal(16, again.GetProperty("answers")[1].GetProperty("answer").GetProperty("count").GetInt32());
        Assert.Contains("Give a default", rig.Error("save_steps", new { path = "steps/x", steps = new object[] { new { tool = "validate", args = new { file = "${x}" } } } }));

        rig.Ok("checkpoint", new { name = "start" });
        rig.Ok("show_in_view", new { file = "patient-everything.json", resource = "Patient", path = "gender" });
        rig.Ok("convert_file", new { file = "patient.xml", format = "json", output = "out/p.json" });
        var diff = rig.Ok("diff", new { since = "start" });
        Assert.True(diff.GetProperty("changed").GetBoolean());
        Assert.Equal(["out/p.json"], Strings(diff, "added"));
        Assert.Contains(Strings(diff, "changed_elements"), c => c.StartsWith("opened patient-everything.json", StringComparison.Ordinal));
        Assert.Single(rig.Call("render_checkpoint", new { name = "start" }).Images);
        var back = rig.Ok("restore_checkpoint", new { name = "start" });
        Assert.Contains("kept", back.GetProperty("note").GetString());
        Assert.Null(rig.Session.View.File);
        Assert.True(File.Exists(Path.Combine(rig.Root, "out", "p.json")));
        Assert.Contains("no checkpoint", rig.Error("diff", new { since = "nope" }));
    });

    [Fact]
    public void With_real_values_allowed_agents_see_the_files_as_they_are() => WithRig(rig =>
    {
        var p = rig.Ok("get_resource", new { file = "patient-everything.json", resource = "Patient/pat-771030" });
        Assert.False(p.GetProperty("deidentified").GetBoolean());
        Assert.Equal("Brightwater", p.GetProperty("json").GetProperty("name")[0].GetProperty("family").GetString());
        Assert.Contains(rig.Ok("list_patients").GetProperty("patients").EnumerateArray(), x => x.GetProperty("mrn").GetString() == "MRN771030");
        rig.Session.SeeRealValues = false;
        Assert.Contains("Patient/pat-771030", rig.Error("get_resource", new { file = "patient-everything.json", resource = "Patient/pat-771030" }));
    }, real: true);

    // ───────────────────────────── protected health information ─────────────────────────────

    /// <summary>
    /// Every patient's (and their contacts') name, identifier, id, address, phone and e-mail in the samples, every
    /// identifier on claims, coverage and encounters, and every date, as written and as YYYYMMDD.
    /// </summary>
    internal static HashSet<string> Phi()
    {
        var phi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? v)
        {
            v = v?.Trim();
            if (v is { Length: >= 4 } && v != "Fernbrook") phi.Add(v);
        }
        var date = new Regex(@"^\d{4}-\d{2}-\d{2}");
        foreach (var name in Samples.All)
        {
            var doc = Samples.Load(name).Document;
            foreach (var r in doc.Resources.Where(r => r.Type is "Patient" or "RelatedPerson"))
            {
                Add(r.Id);
                foreach (var n in (r.Json["name"] is JsonObject one ? new JsonArray(one.DeepClone()) : r.Json["name"] as JsonArray ?? []).OfType<JsonObject>().Concat((r.Json["contact"] as JsonArray ?? []).OfType<JsonObject>().Select(c => c["name"]).OfType<JsonObject>()))
                {
                    Add((string?)n["family"]);
                    foreach (var g in n["given"] as JsonArray ?? []) Add((string?)g);
                }
                foreach (var i in r.Json["identifier"] as JsonArray ?? []) Add((string?)i!["value"]);
                foreach (var t in (r.Json["telecom"] as JsonArray ?? []).Concat((r.Json["contact"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(c => c["telecom"] as JsonArray ?? [])))
                {
                    Add((string?)t!["value"]);
                    if (((string?)t["value"])?.Split('@') is [var user, _]) Add(user);
                }
                foreach (var a in r.Json["address"] as JsonArray ?? [])
                {
                    foreach (var l in a!["line"] as JsonArray ?? []) Add((string?)l);
                    Add((string?)a["city"]);
                    Add((string?)a["postalCode"]);
                }
                if (r.FullUrl != null) Add(r.FullUrl.Split(':', '/')[^1]);
            }
            foreach (var r in doc.Resources)
            {
                if (r.Type == "Coverage") Add((string?)r.Json["subscriberId"]);
                if (r.Type is "Claim" or "Encounter" or "Coverage" or "ExplanationOfBenefit") foreach (var i in r.Json["identifier"] as JsonArray ?? []) Add((string?)i!["value"]);
            }
            foreach (var v in Values(doc.Root)) if (date.IsMatch(v)) { phi.Add(v[..10]); phi.Add(v[..10].Replace("-", "", StringComparison.Ordinal)); }
        }
        // Organizations, locations and practitioners keep their names and addresses.
        foreach (var keep in Samples.All.SelectMany(n => Samples.Load(n).Resources).Where(r => r.Type is "Organization" or "Location" or "Practitioner").SelectMany(r => Values(r.Json)))
            phi.Remove(keep.Trim());
        // A moved date can land on a real one from another file by chance: dates the de-identified files hold
        // themselves aren't counted (a real date leaking would still be caught wherever it isn't also a stand-in).
        var d = new Deidentifier(Key);
        foreach (var name in Samples.All)
            foreach (var v in Values(FhirDocument.Parse(d.Apply(Samples.Text(name)).Text).Root))
                if (date.IsMatch(v)) { phi.Remove(v[..10]); phi.Remove(v[..10].Replace("-", "", StringComparison.Ordinal)); }
        return phi;

        static IEnumerable<string> Values(JsonNode? n) => n switch
        {
            JsonObject o => o.SelectMany(p => Values(p.Value)),
            JsonArray a => a.SelectMany(Values),
            JsonValue v when v.TryGetValue<string>(out var s) => [s],
            _ => [],
        };
    }

    [Fact]
    public void The_list_of_real_values_the_no_leak_test_looks_for_covers_every_kind()
    {
        var phi = Phi();
        foreach (var real in new[] { "Brightwater", "Thaddeus", "MRN771030", "999-83-1167", "(503) 555-0187", "t.brightwater", "77 Larkspur Hollow Road", "1961-04-22", "19610422", "2025-11-04", "2026-11-02", "pat-771030", "Quillfeather", "Rosalind", "MRN204517", "1958-09-14", "pat-204517", "Vantongeren", "Marisol", "1992-07-05", "Bramblewood", "Oddment" })
            Assert.True(phi.Contains(real), real);
        Assert.True(phi.Count > 80, $"{phi.Count}");
    }

    [Fact]
    public void No_tool_result_carries_a_real_name_identifier_address_phone_or_date_when_values_are_de_identified() => WithRig(rig =>
    {
        var phi = Phi();
        var seen = new List<(string Call, string Text)>();
        void Check(string tool, object? args = null)
        {
            var o = rig.Call(tool, args);
            seen.Add(($"{tool} {JsonSerializer.Serialize(args)}", o.Text));
        }

        Check("list_files");
        var files = rig.Ok("list_files").GetProperty("files").EnumerateArray().Select(f => f.GetProperty("file").GetString()!).ToList();
        foreach (var f in files)
        {
            Check("list_resources", new { file = f });
            Check("validate", new { file = f });
            Check("fhirpath", new { expression = "descendants()", file = f });
            Check("fhirpath", new { expression = "descendants().ofType(Reference).resolve()", file = f });
            var count = Samples.Load(f).Resources.Count;
            for (var n = 1; n <= count; n++)
            {
                var r = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Check("get_resource", new { file = f, resource = r });
                Check("get_resource", new { file = f, resource = r, detail = "tree" });
                Check("references", new { file = f, resource = r });
                if (n <= 3) Check("render_view", new { file = f, resource = r });
            }
        }
        Check("list_patients");
        foreach (var p in rig.Ok("list_patients").GetProperty("patients").EnumerateArray())
        {
            Check("patient_chart", new { patient = p.GetProperty("patient").GetString() });
            Check("patient_timeline", new { patient = p.GetProperty("patient").GetString() });
        }
        foreach (var q in new[] { "Patient", "Patient?_sort=birthdate", "Observation?_sort=-date&_include=Observation:subject", "Encounter?_revinclude=Observation:encounter", "Condition?subject.name=a", "Coverage", "Claim", "e", "20", "-0" })
            Check("search", new { query = q });
        Check("find_broken_references");
        Check("server_search", new { request = "Patient?_count=1", pages = 2 });
        Check("server_search", new { request = "Patient/123/$everything", save_as = "leak/server.json" });
        Check("list_resources", new { file = "leak/server.json" });
        Check("convert_file", new { file = "patient-everything.json", format = "xml", output = "leak/everything.xml" });
        Check("convert_file", new { file = "admission-bundle.json", format = "ndjson", output = "leak/admission.ndjson" });
        Check("make_bundle", new { files = new[] { "patient-everything.json", "claim-bundle.json" }, output = "leak/tx.json", type = "transaction" });
        Check("split_bundle", new { file = "admission-bundle.json", folder = "leak/split" });
        Check("deidentify_file", new { file = "patient.xml", output = "leak/patient.json" });
        foreach (var (what, extra) in new (string, object)[] { ("search", new { query = "Patient" }), ("chart", new { patient = "Patient" }), ("problems", new { file = "invalid-bundle.json" }), ("tree", new { file = "claim-bundle.json", resource = "Patient" }), ("fhirpath", new { file = "patient-everything.json", query = "descendants()" }) })
        {
            var args = JsonSerializer.SerializeToNode(extra)!.AsObject();
            args["what"] = what;
            args["output"] = $"leak/{what}.csv";
            Check("export", args);
        }
        Check("show_in_view", new { file = "admission-bundle.json", resource = "Patient", path = "name[0].family" });
        Check("get_view");
        Check("batch", new { steps = new object[] { new { tool = "get_resource", args = new { file = "claim-bundle.json", resource = "Patient" } }, new { tool = "fhirpath", args = new { file = "patient.xml", expression = "name.family" } } } });
        Check("get_recording");

        // Everything the tools said, and every file they wrote.
        var written = Directory.EnumerateFiles(Path.Combine(rig.Root, "leak"), "*", SearchOption.AllDirectories)
            .Select(p => ($"file {Path.GetRelativePath(rig.Root, p)}", File.ReadAllText(p)));
        var leaks = new List<string>();
        foreach (var (call, text) in seen.Concat(written))
            foreach (var real in phi)
                if (text.Contains(real, StringComparison.OrdinalIgnoreCase))
                    leaks.Add($"{call[..Math.Min(call.Length, 120)]}: \"{real}\"");
        Assert.True(seen.Count > 300, $"Only {seen.Count} calls were made.");
        Assert.All(seen.Where(s => s.Text.StartsWith('{')), s => Assert.DoesNotContain("\"deidentified\":false", s.Text));
        Assert.True(leaks.Count == 0, $"{leaks.Count} leaks:\n" + string.Join("\n", leaks.Distinct().Take(60)));
    });

    // ───────────────────────────── recipes ─────────────────────────────

    [Fact]
    public void Every_recipe_runs_call_by_call_on_de_identified_files() => HeadlessApp.Run(() =>
    {
        var recipes = typeof(Recipes).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.GetCustomAttribute<McpServerPromptAttribute>() != null).ToList();
        Assert.Equal(6, recipes.Count);
        foreach (var recipe in recipes)
        {
            using var rig = new Rig();
            var text = (string)recipe.Invoke(null, recipe.GetParameters().Select(_ => (object?)null).ToArray())!;
            var calls = text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith(Recipes.CallMarker, StringComparison.Ordinal)).ToList();
            Assert.True(calls.Count >= 3, recipe.Name);
            foreach (var call in calls)
            {
                var rest = call[Recipes.CallMarker.Length..];
                var space = rest.IndexOf(' ');
                var tool = rest[..space];
                Assert.Contains(tool, ToolNames);
                var args = JsonDocument.Parse(rest[(space + 1)..]).RootElement;
                var outcome = Wait(rig.Bridge.CallAsync(tool, args.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));
                Assert.False(outcome.IsError, $"{recipe.Name}: {tool} failed: {outcome.Text}");
            }
        }
    });

    // ───────────────────────────── the chat ─────────────────────────────

    [Fact]
    public void A_chat_on_a_local_openai_compatible_model_reads_shows_and_its_reply_can_be_undone() => WithRig(rig =>
    {
        var server = new FakeModelServer("http://localhost:1234/v1")
            .Reply(Say("I'll validate it."), Call("c1", "validate", new { file = "invalid-bundle.json" }))
            .Reply(Call("c2", "show_in_view", new { file = "invalid-bundle.json", resource = "Patient", path = "gender" }))
            .Reply(Say("It has thirteen errors; the patient's gender code is the first."));
        var chat = new ChatSession(rig.Bridge) { Provider = ChatProvider.OpenAICompatible, Server = server.Client(), ServerModel = "qwen/qwen3-8b" };
        Wait(chat.SendAsync("why doesn't invalid-bundle.json validate?").ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }));

        Assert.Equal(["validate", "show_in_view"], chat.Entries.OfType<ToolEntry>().Select(t => t.Name));
        Assert.All(chat.Entries.OfType<ToolEntry>(), t => Assert.False(t.IsError, t.Result));
        var system = (string?)server.Requests[0]["messages"]![0]!["content"];
        Assert.Contains("AVA FHIR Explorer", system);
        Assert.Contains("de-identified", system);
        Assert.Contains("\"deidentified\":true", (string?)server.Requests[1]["messages"]!.AsArray().Last()!["content"]);
        Assert.EndsWith("invalid-bundle.json", rig.Session.View.File);

        var undo = Assert.Single(chat.Entries.OfType<ReplyUndoEntry>());
        Assert.Contains("view changed", undo.Summary);
        Assert.True(Wait(chat.UndoReplyAsync(undo)));
        Assert.Null(rig.Session.View.File);
    });

    [Fact]
    public void A_chat_on_a_local_server_that_speaks_the_messages_api_uses_the_core_tools() => WithRig(rig =>
    {
        var claude = new FakeMessagesServer()
            .Reply(new FakeMessagesServer.ToolUse("t1", "search", new { query = "Observation?code=4548-4&_sort=-date&_count=1" }))
            .Reply(new FakeMessagesServer.Words("The latest HbA1c is 6.8%."));
        var client = new Anthropic.AnthropicClient { ApiKey = "local", BaseUrl = "http://localhost:1234", HttpClient = new HttpClient(claude) };
        var chat = new ChatSession(rig.Bridge) { Provider = ChatProvider.Anthropic, Client = client, Model = "qwen/qwen3-8b", ClaudeServer = "localhost:1234", ClaudeCoreToolsOnly = true, ClaudeSeesPictures = false };
        Wait(chat.SendAsync("what was the latest HbA1c?").ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }));

        Assert.Equal("http://localhost:1234/v1/messages", claude.Urls[0]);
        Assert.Equal("qwen/qwen3-8b", (string?)claude.Requests[0]["model"]);
        var offered = claude.Requests[0]["tools"]!.AsArray().Select(t => (string?)t!["name"]).ToList();
        Assert.Equal(ChatTools.Core.Order(), offered.Order());
        Assert.Contains("core set", (string?)claude.Requests[0]["system"]![0]!["text"]);
        var call = Assert.Single(chat.Entries.OfType<ToolEntry>());
        Assert.False(call.IsError, call.Result);
        Assert.Contains("4548-4", call.Result);
        Assert.Empty(chat.Entries.OfType<ReplyUndoEntry>());
        Assert.Equal("The model", chat.Who);
        Assert.Null(chat.Price);
    });
}
