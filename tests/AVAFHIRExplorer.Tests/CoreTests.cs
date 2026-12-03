using System.Net;
using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.FhirPath;
using AVAFHIRExplorer.Core.Server;

namespace AVAFHIRExplorer.Tests;

/// <summary>The FHIR library on the samples: definitions, reading, FHIRPath, search, validation, chart, references, conversions and the server client.</summary>
public sealed class CoreTests
{
    private static FhirLibrary All() => new(Directory.GetFiles(Samples.Folder).Select(f => FhirFile.Load(f)));

    private static FhirFile Everything(FhirLibrary lib) => lib.Files.First(f => f.Name == "patient-everything.json");

    // ───────────────────────────── definitions ─────────────────────────────

    [Fact]
    public void The_r4_definitions_are_all_there()
    {
        Assert.Equal(146, R4.Resources.Count());
        Assert.Contains("ExplanationOfBenefit", R4.Resources);
        var patient = R4.Type("Patient")!;
        Assert.True(R4.Is("Patient", "DomainResource"));
        Assert.True(R4.IsResource("Observation"));
        Assert.False(R4.IsResource("HumanName"));
        var gender = patient.ByPath["Patient.gender"];
        Assert.Equal("0..1", gender.Cardinality);
        Assert.Contains("male", R4.ValueSet(gender.Binding)!.Select(c => c.Code));
        Assert.Contains(patient.ChildrenOf("Patient.contact"), e => e.Name == "relationship");
        Assert.Contains(patient.ByPath["Patient.contact"].Rules, r => r.Key == "pat-1");
        var value = R4.Type("Observation")!.ByPath["Observation.value[x]"];
        Assert.True(value.IsChoice);
        Assert.Contains("Quantity", value.TypeCodes);
        Assert.Contains(R4.SearchParams("Observation"), p => p.Name == "value-quantity" && p.Type == "quantity");
        Assert.Contains(R4.SearchParams("Observation"), p => p.Name == "_id");
        Assert.Equal("reference", R4.SearchParam("Encounter", "patient")!.Type);
        Assert.Equal("Final", R4.Display("http://hl7.org/fhir/ValueSet/observation-status|4.0.1", "final") ?? R4.Display("http://hl7.org/fhir/ValueSet/observation-status", "final"));
    }

    // ───────────────────────────── reading ─────────────────────────────

    [Fact]
    public void Json_xml_and_ndjson_read_as_their_resources()
    {
        var bundle = Samples.Load("patient-everything.json");
        Assert.Equal(FhirFormat.Json, bundle.Format);
        Assert.Equal(55, bundle.Resources.Count);
        Assert.Equal("searchset", bundle.Document.BundleType);
        Assert.Equal("Patient/pat-771030", bundle.Document.Find("Patient").Reference);
        Assert.Equal("obs-a1c-001", bundle.Document.Find(bundle.Document.Find("Observation/obs-a1c-001").Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).Id);

        var xml = Samples.Load("patient.xml");
        Assert.Equal(FhirFormat.Xml, xml.Format);
        var p = xml.Resources.Single();
        Assert.Equal("1992-07-05", (string?)p.Json["birthDate"]);
        Assert.Equal("E", (string?)p.Json["name"]![0]!["given"]![1]);

        var nd = Samples.Load("observations.ndjson");
        Assert.Equal(FhirFormat.Ndjson, nd.Format);
        Assert.Equal(24, nd.Resources.Count);
        Assert.All(nd.Resources, r => Assert.Equal("Observation", r.Type));
    }

    [Fact]
    public void Xml_and_json_convert_both_ways_and_come_back_the_same()
    {
        foreach (var name in new[] { "patient.xml", "patient-everything.json", "admission-bundle.json", "claim-bundle.json" })
        {
            var f = Samples.Load(name);
            var xml = FhirXml.FromJson(f.Document.Root);
            Assert.StartsWith("<", xml.TrimStart());
            var again = FhirXml.ToJson(xml);
            Assert.True(JsonNode.DeepEquals(f.Document.Root, again), name);
        }
        var patient = FhirXml.FromJson(Samples.Load("patient-everything.json").Document.Find("Patient").Json.AsObject());
        Assert.True(patient.IndexOf("<identifier>", StringComparison.Ordinal) < patient.IndexOf("<name>", StringComparison.Ordinal), "elements go in the definitions' order");
        Assert.Contains("<id value=\"pat-771030\" />", patient);
    }

    [Fact]
    public void Bundles_are_made_and_split_and_ndjson_written()
    {
        var f = Samples.Load("patient-everything.json");
        var some = f.Resources.Take(4).ToList();
        var tx = Bundles.Make(some, "transaction");
        Assert.Equal("transaction", (string?)tx["type"]);
        Assert.Equal("PUT", (string?)tx["entry"]![0]!["request"]!["method"]);
        Assert.Equal("Patient/pat-771030", (string?)tx["entry"]![0]!["request"]!["url"]);
        Assert.DoesNotContain(Validator.Check(FhirFile.Parse(Bundles.Json(tx), "tx.json")), p => p.Severity == Severity.Error);
        var lines = Bundles.Ndjson(f.Resources).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(55, lines.Length);
        Assert.Equal(55, FhirFile.Parse(string.Join("\n", lines), "x.ndjson").Resources.Count);
        Assert.Equal("Patient-pat-771030.json", Bundles.FileName(f.Resources[0]));
        Assert.Equal(Bundles.Urn(f.Resources[0], 0), Bundles.Urn(f.Resources[0], 0));
    }

    // ───────────────────────────── FHIRPath ─────────────────────────────

    private static List<string> Eval(string expression, string? type = null)
    {
        var lib = All();
        var engine = new FhirPathEngine(lib);
        return Everything(lib).Resources.Where(r => type == null || r.Type == type).SelectMany(r => engine.Evaluate(r, expression)).Select(n => n.Text).ToList();
    }

    [Fact]
    public void Fhirpath_navigates_filters_and_follows_references()
    {
        Assert.Equal(["Brightwater"], Eval("Patient.name.where(use = 'official').family"));
        Assert.Equal(["8.4", "8.1", "7.7", "7.4", "7.2", "7.0", "6.8"], Eval("Observation.where(code.coding.code = '4548-4').value.value"));
        Assert.Equal(["6.8", "163"], Eval("DiagnosticReport.result.resolve().value.value"));
        Assert.Equal(["obs-bp-001", "obs-bp-002", "obs-bp-003"], Eval("Observation.where(component.where(code.coding.code = '8480-6').value.value > 140).id"));
        Assert.Equal(["true"], Eval("birthDate < @1970-01-01", "Patient"));
        Assert.Equal(["1", "1", "2"], Eval("descendants().ofType(Reference).count()", "Condition"));
        Assert.Equal(["Thaddeus O"], Eval("name.given.join(' ')", "Patient"));
        Assert.Equal(["true"], Eval("identifier.where(type.coding.code = 'MR').exists()", "Patient"));
        Assert.Equal(["MRN771030"], Eval("iif(active, identifier.first().value, 'inactive')", "Patient"));
        Assert.Equal(["true"], Eval("gender.memberOf('http://hl7.org/fhir/ValueSet/administrative-gender')", "Patient"));
        Assert.Equal(5, Eval("where(code.coding.code = '4548-4' and (value as Quantity).value > 7).exists()", "Observation").Count(v => v == "true"));
        var ex = Assert.Throws<FhirPathException>(() => FhirPathEngine.Compile("name.where(use = "));
        Assert.Contains("expected", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────── search ─────────────────────────────

    private static SearchResult Find(string query) => Search.Run(All(), FhirQuery.Parse(query), 500);

    [Fact]
    public void Search_takes_r4s_parameters_prefixes_modifiers_chains_and_includes()
    {
        Assert.Equal(7, Find("Observation?code=http://loinc.org|4548-4").Matches);
        var since = Find("Observation?code=4548-4&date=ge2026-01-01&_sort=-date");
        Assert.Equal(6, since.Matches);
        Assert.Equal("obs-a1c-007", since.Hits[0].Item.Resource.Id);
        Assert.Equal("pat-771030", Assert.Single(Find("Patient?family=brightwater").Hits).Item.Resource.Id);
        Assert.Equal(3, Find("Condition?subject.name=brightwater").Matches);
        var revinclude = Find("Encounter?patient=Patient/pat-771030&_revinclude=Observation:encounter");
        Assert.Equal(7, revinclude.Matches);
        Assert.Equal(35, revinclude.Hits.Count(h => h.Included));
        Assert.Equal(5, Find("Observation?value-quantity=gt7|http://unitsofmeasure.org|%").Matches);
        Assert.Equal(0, Find("MedicationRequest?patient=Patient/pat-771030&status:not=active").Matches);
        Assert.Equal(2, Find("MedicationRequest?patient=Patient/pat-771030&status=active").Matches);
        Assert.Equal(2, Find("Patient?birthdate=lt1970").Matches);
        Assert.Equal(1, Find("Patient?identifier=MRN771030").Matches);
        Assert.Equal(1, Find("Patient?family:exact=Brightwater").Matches);
        Assert.Equal(0, Find("Patient?family:exact=brightwater").Matches);
        Assert.Equal(3, Find("Condition?subject=Patient/pat-771030&_count=3").Hits.Count);
        Assert.True(Find("Brightwater").Matches >= 3);
        Assert.Contains("no search parameter \"nonsense\"", Assert.Throws<ArgumentException>(() => Find("Observation?nonsense=1")).Message);
        Assert.Contains("ignored", Find("Observation?_summary=true").Notes.Single());
    }

    // ───────────────────────────── validation ─────────────────────────────

    [Fact]
    public void The_good_samples_validate_and_the_bad_one_has_each_planted_problem()
    {
        var lib = All();
        foreach (var f in lib.Files.Where(f => f.Name != "invalid-bundle.json"))
            Assert.True(Validator.Check(f, lib).Count == 0, $"{f.Name}: {string.Join(" / ", Validator.Check(f, lib).Select(p => p.Location + " " + p.Text))}");
        var bad = lib.Files.First(f => f.Name == "invalid-bundle.json");
        var problems = Validator.Check(bad, lib);
        string Of(string location) => Assert.Single(problems, p => p.Location == location && p.Severity == Severity.Error).Text;
        Assert.Contains("is used by entry 0 too", Of("Bundle.entry[1].fullUrl"));
        Assert.Contains("male, female, other, unknown", Of("Patient.gender"));
        Assert.Contains("it's an array", Of("Patient.name"));
        Assert.Contains("no element \"favouriteColour\"", Of("Patient.favouriteColour"));
        Assert.Contains("empty string", Of("Patient.telecom[0].value"));
        Assert.StartsWith("pat-1", Of("Patient.contact[0]"));
        Assert.Contains("\"done\"", Of("Observation.status"));
        Assert.Contains("a number (no quotes)", Of("Observation.valueQuantity.value"));
        Assert.StartsWith("obs-6", Of("Observation"));
        Assert.StartsWith("per-1", Of("Observation.effectivePeriod"));
        Assert.Contains("not a Practitioner", Of("Encounter.subject"));
        Assert.Contains("required (1..1)", Of("Encounter.status"));
        Assert.Contains(problems, p => p.Severity == Severity.Warning && p.Text.Contains("pat-missing", StringComparison.Ordinal));
        Assert.Contains("a day there is", Of("Patient.birthDate"));
        Assert.Equal(13, problems.Count(p => p.Severity == Severity.Error));
        // With nothing else open, the practitioner can't be found either.
        Assert.Equal(2, Validator.Check(FhirFile.Load(Samples.Path("invalid-bundle.json"))).Count(p => p.Severity == Severity.Warning));
    }

    // ───────────────────────────── the chart and references ─────────────────────────────

    [Fact]
    public void A_patients_chart_gathers_every_file_with_trends()
    {
        var lib = All();
        var patients = Chart.Patients(lib);
        var p = patients.First(x => x.Reference == "Patient/pat-771030");
        Assert.Equal("Thaddeus O. Brightwater", p.Name);
        Assert.Equal("MRN771030", p.Mrn);
        var c = Chart.Build(lib, p.Patient);
        Assert.Contains(c.Demographics, d => d.Label == "Born" && d.Value.StartsWith("1961-04-22", StringComparison.Ordinal));
        Assert.Equal(3, c.Section("Problems").Count());
        Assert.Equal(7, c.Section("Encounters").Count());
        Assert.Equal(2, c.Section("Medications").Count());
        var a1c = c.Series.First(s => s.Code == "4548-4");
        Assert.Equal(7, a1c.Points.Count);
        Assert.Equal(6.8m, a1c.Latest.Value);
        Assert.True(a1c.Latest.Abnormal);
        Assert.Equal(5.6m, a1c.High);
        Assert.True(a1c.Points.Zip(a1c.Points.Skip(1)).All(x => x.First.When < x.Second.When));
        // The NDJSON's heart rates for this patient join the visits'.
        Assert.True(c.Series.First(s => s.Code == "8867-4").Points.Count > 7);
        Assert.True(c.Timeline.Zip(c.Timeline.Skip(1)).All(x => x.First.When <= x.Second.When));
    }

    [Fact]
    public void References_are_followed_both_ways_and_dangling_ones_found()
    {
        var lib = All();
        var f = Everything(lib);
        var a1c = new Located(f, f.Document.Find("Observation/obs-a1c-007"));
        var outgoing = References.From(lib, a1c);
        Assert.Equal(["Observation.subject", "Observation.encounter"], outgoing.Select(l => l.Path));
        Assert.All(outgoing, l => Assert.True(l.Resolved));
        Assert.Equal("DiagnosticReport/dr-2026-11", Assert.Single(References.To(lib, a1c)).From.Resource.Reference);
        Assert.Equal("Patient/pat-missing", Assert.Single(References.Dangling(lib)).Reference);
        var tree = FhirTree.Resource(f.Document, a1c.Resource, lib);
        var subject = tree.Flatten().First(n => n.Path.EndsWith(":subject", StringComparison.Ordinal));
        Assert.Equal("Patient/pat-771030", subject.Target!.Resource.Reference);
        Assert.Equal("Final", tree.Flatten().First(n => n.Path.EndsWith(":status", StringComparison.Ordinal)).Brief);
        // A highlight covers exactly the value in the JSON.
        var value = tree.Flatten().First(n => n.Path.EndsWith(":valueQuantity.value", StringComparison.Ordinal));
        Assert.Equal("6.8", f.Document.Text.Substring(value.Start, value.Length));
    }

    // ───────────────────────────── exports ─────────────────────────────

    [Fact]
    public void Exports_write_csv_and_xlsx()
    {
        var root = Directory.CreateTempSubdirectory("fhir-export-").FullName;
        var lib = All();
        var c = Chart.Build(lib, Chart.Patients(lib).First(x => x.Reference == "Patient/pat-771030").Patient);
        Export.Write(Path.Combine(root, "chart.csv"), Export.Chart(c));
        Export.Write(Path.Combine(root, "results.xlsx"), Export.Results(c.Series));
        Export.Write(Path.Combine(root, "hits.csv"), Export.Hits(Find("Observation?code=4548-4").Hits));
        Assert.Contains("Hemoglobin A1c", File.ReadAllText(Path.Combine(root, "hits.csv")) + File.ReadAllText(Path.Combine(root, "chart.csv")));
        Assert.True(new FileInfo(Path.Combine(root, "results.xlsx")).Length > 1000);
        Assert.Equal(8, File.ReadAllLines(Path.Combine(root, "hits.csv")).Length);
    }

    // ───────────────────────────── the server client ─────────────────────────────

    /// <summary>A FHIR server in a handler: metadata, a two-page search, a read and $everything, noting every request.</summary>
    internal sealed class FakeServer : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Auth)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Seen.Add((request.Method, url, request.Headers.Authorization?.ToString()));
            var path = request.RequestUri.PathAndQuery;
            string? body = path.EndsWith("/$everything", StringComparison.Ordinal) && path != "/fhir/Patient/nobody/$everything" ? Samples.Text("patient-everything.json")
                : path.StartsWith("/fhir/Patient?", StringComparison.Ordinal) && !path.Contains("brightwater", StringComparison.Ordinal) ? Page(path.Contains("page=2", StringComparison.Ordinal) ? 1 : 0, path.Contains("page=2", StringComparison.Ordinal) ? null : "https://fake.example/fhir/Patient?_count=1&page=2")
                : path switch
            {
                "/fhir/metadata" => """{"resourceType":"CapabilityStatement","status":"active","date":"2026-01-01","kind":"instance","fhirVersion":"4.0.1","format":["json"],"software":{"name":"Fake FHIR","version":"1.2"},"rest":[{"mode":"server","resource":[{"type":"Patient","interaction":[{"code":"read"},{"code":"search-type"}],"searchParam":[{"name":"name","type":"string"},{"name":"birthdate","type":"date"}]},{"type":"Observation","interaction":[{"code":"read"}]}]}]}""",
                "/fhir/Patient?name=brightwater" => Page(0, "https://fake.example/fhir/Patient?name=brightwater&page=2"),
                "/fhir/Patient?name=brightwater&page=2" => Page(1, null),
                "/fhir/Patient/pat-771030" => Bundles.Json(Samples.Load("patient-everything.json").Document.Find("Patient").Json),
                "/fhir/Patient/pat-771030/$everything" => Samples.Text("patient-everything.json"),
                _ => null,
            };
            var response = body == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"resourceType":"OperationOutcome","issue":[{"severity":"error","code":"not-found","diagnostics":"No such resource"}]}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/fhir+json");
            return Task.FromResult(response);
        }

        private static string Page(int n, string? next)
        {
            var all = Samples.Load("patient-everything.json");
            var bundle = new JsonObject
            {
                ["resourceType"] = "Bundle",
                ["type"] = "searchset",
                ["total"] = 2,
                ["link"] = next != null ? new JsonArray(new JsonObject { ["relation"] = "next", ["url"] = next }) : new JsonArray(),
                ["entry"] = new JsonArray(new JsonObject { ["fullUrl"] = $"https://fake.example/fhir/Practitioner/x{n}", ["resource"] = all.Resources[n].Json.DeepClone() }),
            };
            return Bundles.Json(bundle);
        }
    }

    [Fact]
    public async Task The_client_reads_a_server_with_get_only_and_pages_and_stays_on_its_host()
    {
        var fake = new FakeServer();
        using var client = new FhirClient("https://fake.example/fhir/", new ServerAuth("bearer", "s3cret"), fake);
        var info = FhirClient.Describe(await client.CapabilitiesAsync());
        Assert.Equal("4.0.1", info.FhirVersion);
        Assert.Contains("Fake FHIR", info.Software);
        Assert.Equal(["name", "birthdate"], info.Resources.First(r => r.Type == "Patient").SearchParams);

        var page = await client.SearchAsync("Patient?name=brightwater");
        Assert.Equal(Origin.Server, page.Origin);
        Assert.Equal(2, page.Document.Total);
        var next = await client.NextAsync(page);
        Assert.NotNull(next);
        Assert.Null(await client.NextAsync(next));

        var deid = new Deidentifier(Enumerable.Range(3, 32).Select(i => (byte)i).ToArray());
        var everything = await client.EverythingAsync("pat-771030", deid);
        Assert.True(everything.Deidentified);
        Assert.Equal(55, everything.Resources.Count);
        Assert.DoesNotContain("Brightwater", everything.Text);

        var missing = await Assert.ThrowsAsync<FhirServerException>(() => client.ReadAsync("Patient/nobody"));
        Assert.Equal(404, missing.Status);
        Assert.Contains("No such resource", missing.Message);
        Assert.Throws<ArgumentException>(() => client.UrlOf("https://elsewhere.example/fhir/Patient"));

        Assert.All(fake.Seen, s => Assert.Equal(HttpMethod.Get, s.Method));
        Assert.All(fake.Seen, s => Assert.Equal("Bearer s3cret", s.Auth));
        Assert.All(fake.Seen, s => Assert.StartsWith("https://fake.example/fhir/", s.Url));
    }
}
