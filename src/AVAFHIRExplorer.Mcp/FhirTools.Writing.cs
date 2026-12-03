using System.ComponentModel;
using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.FhirPath;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AVAFHIRExplorer.Mcp;

/// <summary>
/// The tools that make new files in the working folder: conversions (JSON, XML, NDJSON), Bundles made from resources
/// or split into them, de-identified copies and exports. None writes over a file that was there before (only over one
/// this session wrote), and what they write comes from what the agent may see: de-identified unless the person lets
/// agents see real values.
/// </summary>
public sealed partial class FhirTools
{
    [McpServerTool(Name = "convert_file", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a file in another FHIR format as a new file: JSON (indented), XML (FHIR's XML form, elements in the order the definitions give) or NDJSON (one resource a line, as bulk data is). A Bundle written as NDJSON gives its entries' resources; NDJSON written as JSON or XML gives a collection Bundle.")]
    public Task<string> ConvertFile(
        [Description(FileHelp)] string file,
        [Description("json, xml or ndjson.")] string format,
        [Description("The new file, relative to the working folder: \"xml/patient.xml\".")] string output,
        CancellationToken cancel = default) =>
        Write("converted a file", output, "A FHIR file", [".json", ".xml", ".ndjson", ".jsonl"], (lens, full) =>
        {
            var f = Load(file, lens);
            var text = format.Trim().ToLowerInvariant() switch
            {
                "json" => Bundles.Json(f.Document.Root),
                "xml" => FhirXml.FromJson(f.Document.Root),
                "ndjson" => Bundles.Ndjson(f.Resources),
                _ => throw new ArgumentException("format is json, xml or ndjson."),
            };
            File.WriteAllText(full, text);
            return new JsonObject { ["format"] = format.Trim().ToLowerInvariant(), ["resources"] = f.Resources.Count };
        }, cancel);

    [McpServerTool(Name = "make_bundle", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Puts resources from one or more files into one new Bundle: a collection, or a transaction or batch ready to send to a server (PUT Type/id for resources with an id, POST Type for those without). Optionally only the resources a search finds (Patient?_id=p1&_revinclude=Observation:subject gives a patient with their observations).")]
    public Task<string> MakeBundle(
        [Description("The files to take resources from, relative to the working folder.")] List<string> files,
        [Description("The new file, relative to the working folder: \"bundles/patient.json\".")] string output,
        [Description("collection (the default), transaction or batch.")] string type = "collection",
        [Description("Only the resources this search finds (with what it includes). Optional.")] string? query = null,
        CancellationToken cancel = default) =>
        Write("made a Bundle", output, "A FHIR Bundle", [".json", ".xml"], (lens, full) =>
        {
            if (files.Count == 0) throw new ArgumentException("Name at least one file.");
            var loaded = LoadAll(files, lens);
            var resources = query is { Length: > 0 }
                ? Search.Run(new FhirLibrary(loaded), FhirQuery.Parse(query), 100_000).Hits.Select(h => h.Item.Resource).Distinct().ToList()
                : loaded.SelectMany(f => f.Resources).ToList();
            if (resources.Count == 0) throw new ArgumentException("There are no resources to put in it.");
            var bundle = Bundles.Make(resources, type.Trim().ToLowerInvariant());
            File.WriteAllText(full, full.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? FhirXml.FromJson(bundle) : Bundles.Json(bundle));
            return new JsonObject
            {
                ["type"] = type.Trim().ToLowerInvariant(),
                ["entries"] = resources.Count,
                ["resources"] = new JsonArray(resources.GroupBy(r => r.Type).Select(g => (JsonNode)$"{g.Key} ×{g.Count()}").ToArray()),
            };
        }, cancel);

    [McpServerTool(Name = "split_bundle", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Writes each resource of a Bundle (or NDJSON file) as a file of its own in a new folder inside the working folder, named Type-id.json (Patient-p1.json).")]
    public Task<string> SplitBundle(
        [Description(FileHelp)] string file,
        [Description("The new folder, relative to the working folder: \"split/everything\".")] string folder,
        CancellationToken cancel = default) =>
        Read("split a Bundle", lens =>
        {
            var f = Load(file, lens);
            var dir = _files.Resolve(folder.TrimEnd('/') + "/x.json", "A folder", [".json"]);
            dir = Path.GetDirectoryName(dir)!;
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) throw new IOException($"{folder} isn't empty; give a new folder.");
            Directory.CreateDirectory(dir);
            var written = new JsonArray();
            foreach (var r in f.Resources)
            {
                var target = Path.Combine(dir, Bundles.FileName(r));
                if (File.Exists(target)) target = Path.Combine(dir, Bundles.FileName(r).Replace(".json", $"-{r.Number}.json", StringComparison.Ordinal));
                File.WriteAllText(target, Bundles.Json(r.Json));
                _files.Wrote(target);
                written.Add(_files.Relative(target));
            }
            return new JsonObject { ["folder"] = _files.Relative(dir), ["files"] = written };
        }, cancel);

    [McpServerTool(Name = "deidentify_file", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a de-identified copy of a FHIR file as a new file in the working folder: patients' and related people's names, identifiers, resource ids (and the references and fullUrls that use them), addresses, phone numbers and e-mail replaced with consistent stand-ins (the same as this session's other calls give), dates moved back by the same number of days for each patient so intervals hold, and narratives and notes removed. Codes, results and structure stay. Says what it replaced.")]
    public Task<string> DeidentifyFile(
        [Description(FileHelp)] string file,
        [Description("The new file to write, relative to the working folder: \"deidentified/everything.json\".")] string output,
        CancellationToken cancel = default) =>
        Write("de-identified a file", output, "A de-identified copy", [""], (_, full) =>
        {
            var source = _files.Existing(file);
            if (source == full) throw new IOException("The copy needs a name of its own; the original is never written over.");
            var result = host.Deidentifier.Load(source);
            File.WriteAllText(full, result.Text);
            return new JsonObject { ["replaced"] = result.Summary };
        }, cancel);

    [McpServerTool(Name = "export", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("Writes a table to a new .csv or .xlsx file in the working folder: \"search\" (the hits for query), \"chart\" (a patient's chart, every row), \"results\" (a patient's results over time), \"problems\" (a file's validation problems), \"tree\" (a resource's tree with definitions) or \"fhirpath\" (an expression's results over a file).")]
    public Task<string> ExportFile(
        [Description("search, chart, results, problems, tree or fhirpath.")] string what,
        [Description("The new file, relative to the working folder: \"exports/a1c.xlsx\".")] string output,
        [Description("The file (for problems, tree and fhirpath).")] string? file = null,
        [Description("For tree: the resource. Default 1.")] string resource = "1",
        [Description("For search: the query. For fhirpath: the expression.")] string? query = null,
        [Description("For chart and results: the patient (default: the one the files say most about).")] string? patient = null,
        CancellationToken cancel = default) =>
        Write("exported", output, "An export", [".csv", ".xlsx"], (lens, full) =>
        {
            string NeedFile() => file ?? throw new ArgumentException($"Exporting {what} needs file.");
            string NeedQuery() => query ?? throw new ArgumentException($"Exporting {what} needs query.");
            ExportTable table;
            switch (what.Trim().ToLowerInvariant())
            {
                case "search":
                    table = Export.Hits(Search.Run(new FhirLibrary(LoadAll(null, lens)), FhirQuery.Parse(NeedQuery()), 100_000).Hits);
                    break;
                case "chart" or "results":
                {
                    var lib = new FhirLibrary(LoadAll(null, lens));
                    var c = Chart.Build(lib, FindPatient(lib, patient).Patient);
                    table = what.Trim().ToLowerInvariant() == "chart" ? Export.Chart(c) : Export.Results(c.Series);
                    break;
                }
                case "problems":
                {
                    var f = Load(NeedFile(), lens);
                    table = Export.Problems(Validator.Check(f, new FhirLibrary(LoadAll(null, lens).Where(x => x.Path != f.Path).Prepend(f))).Select(p => (f.Path, p)));
                    break;
                }
                case "tree":
                {
                    var f = Load(NeedFile(), lens);
                    table = Export.Tree(resource, [FhirTree.Resource(f.Document, f.Document.Find(resource), FhirLibrary.Of(f))]);
                    break;
                }
                case "fhirpath":
                {
                    var f = Load(NeedFile(), lens);
                    var engine = new FhirPathEngine(new FhirLibrary(LoadAll(null, lens)));
                    var expr = FhirPathEngine.Compile(NeedQuery());
                    table = Export.Evaluated(NeedQuery(), f.Resources.SelectMany(r => engine.Evaluate(AVAFHIRExplorer.Core.FhirPath.Node.Of(r), expr).Select(n => (r.Reference, n))));
                    break;
                }
                default:
                    throw new ArgumentException("what is search, chart, results, problems, tree or fhirpath.");
            }
            Export.Write(full, table);
            return new JsonObject { ["rows"] = table.Rows.Count, ["columns"] = new JsonArray(table.Columns.Select(c => (JsonNode)c).ToArray()) };
        }, cancel);

    /// <summary>Runs a call that writes one new file in the working folder, and answers with where it went.</summary>
    private async Task<string> Write(string action, string output, string what, string[] extensions, Func<Deidentifier?, string, JsonObject> work, CancellationToken cancel)
    {
        var lens = await Lens(cancel).ConfigureAwait(false);
        try
        {
            var full = extensions is [""] ? _files.Resolve(output) : _files.Resolve(output, what, extensions);
            _files.CheckWritable(full);
            var result = await Task.Run(() => work(lens, full), cancel).ConfigureAwait(false);
            _files.Wrote(full);
            result["wrote"] = _files.Relative(full);
            result["deidentified"] = lens != null || action == "de-identified a file";
            await Run(action, _ => true, cancel).ConfigureAwait(false);
            return result.ToJsonString(Json.Options);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }
}
