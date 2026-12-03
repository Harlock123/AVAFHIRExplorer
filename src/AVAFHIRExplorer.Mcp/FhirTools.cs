using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.FhirPath;
using AVAFHIRExplorer.Core.Server;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AVAFHIRExplorer.Mcp;

/// <summary>
/// The MCP tools: what an agent can do with FHIR files and the connected server. They read files in the working
/// folder (the <see cref="Workspace"/>) and, read-only, the FHIR server the person connected to; the only things they
/// write are new files inside the working folder (conversions, Bundles, de-identified copies, exports, steps files).
/// Unless the person lets agents see real values, everything is de-identified as it is read, with the session's one
/// key, so stand-ins match from call to call and file to file. Failures come back as MCP tool errors
/// (<see cref="McpException"/>) with a message that says what to do instead.
/// </summary>
/// <remarks>The parameter names are the JSON names agents see, hence snake_case. Resources count from 1, as a person reading the file would.</remarks>
public sealed partial class FhirTools(IExplorerHost host)
{
    private readonly Workspace _files = new(() => host.Root);

    /// <summary>The most search hits, results or events a call returns.</summary>
    public const int MaxResults = 500;

    private const string FileHelp = "The file, relative to the working folder (list_files shows them).";
    private const string ResourceHelp = "Which resource: its number in the file (from 1), Type/id (Patient/pat-1), or a type (the first Observation). Default 1.";
    private const string FilesHelp = "The files to look in, relative to the working folder. Default: every FHIR file there.";
    private const string PatientHelp = "The patient: Patient/id, their medical record number, or (part of) their name. Default: the patient the files say most about.";

    // ───────────────────────────── files and resources ─────────────────────────────

    [McpServerTool(Name = "list_files", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Lists the FHIR files in the working folder (and its subfolders), found by their content whatever their extension: JSON with a resourceType, NDJSON bulk data (one resource a line) or FHIR XML. Each with what it holds: a Bundle's type and its resources by type. Start here.")]
    public Task<string> ListFiles(
        [Description("A folder inside the working folder to list instead. Optional.")] string? folder = null,
        CancellationToken cancel = default) =>
        Read("listed the files", lens =>
        {
            var (list, more) = _files.List(folder);
            var files = new JsonArray();
            foreach (var path in list)
            {
                try
                {
                    var f = Load(path, lens);
                    files.Add(new JsonObject
                    {
                        ["file"] = path,
                        ["format"] = f.Format.ToString().ToUpperInvariant(),
                        ["holds"] = f.Summary,
                        ["types"] = new JsonArray(f.Resources.GroupBy(r => r.Type).Select(g => (JsonNode)$"{g.Key} ×{g.Count()}").ToArray()),
                    });
                }
                catch (Exception e) when (e is FormatException or IOException)
                {
                    files.Add(new JsonObject { ["file"] = path, ["problem"] = e.Message });
                }
            }
            var result = new JsonObject { ["folder"] = _files.Root, ["count"] = list.Count, ["files"] = files };
            if (more) result["note"] = $"Only the first {Workspace.MaxListed} are listed. Name a folder to see the rest.";
            if (list.Count == 0) result["note"] = "No FHIR files here.";
            return result;
        }, cancel);

    [McpServerTool(Name = "list_resources", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("The resources in a file, each with its number (from 1), type, id, a caption (a patient's name, a test and its value, a condition) and when it happened; and the Bundle's type, total and links.")]
    public Task<string> ListResources(
        [Description(FileHelp)] string file,
        [Description("Only resources of this type (Observation). Optional.")] string? type = null,
        CancellationToken cancel = default) =>
        Read("listed the resources", lens =>
        {
            var f = Load(file, lens);
            var d = f.Document;
            var rs = f.Resources.Where(r => type == null || r.Type.Equals(type.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            return new JsonObject
            {
                ["file"] = file,
                ["holds"] = f.Summary,
                ["bundle_type"] = d.BundleType,
                ["total"] = d.Total,
                ["next"] = d.Link("next"),
                ["count"] = rs.Count,
                ["resources"] = new JsonArray(rs.Take(MaxResults).Select(r => (JsonNode)Brief(r)).ToArray()),
                ["note"] = rs.Count > MaxResults ? $"Only the first {MaxResults} are listed; give a type to narrow it." : null,
            };
        }, cancel);

    internal static JsonObject Brief(FhirResource r) => new()
    {
        ["resource"] = r.Number,
        ["type"] = r.Type,
        ["id"] = r.Id,
        ["caption"] = FhirDescriptions.Caption(r) is { Length: > 0 } c ? c : null,
        ["when"] = Chart.When(r).Text is { Length: > 0 } w ? w : null,
    };

    [McpServerTool(Name = "get_resource", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("A resource: as JSON (detail \"json\", the default), or as the window's tree (detail \"tree\") with each element's R4 definition beside its value (type, cardinality, what it is, what a code means, and what a reference points to among the open files).")]
    public Task<string> GetResource(
        [Description(FileHelp)] string file,
        [Description(ResourceHelp)] string resource = "1",
        [Description("\"json\" or \"tree\".")] string detail = "json",
        CancellationToken cancel = default) =>
        Read("read a resource", lens =>
        {
            var f = Load(file, lens);
            var r = f.Document.Find(resource);
            var o = new JsonObject { ["file"] = file, ["resource"] = r.Number, ["type"] = r.Type, ["id"] = r.Id, ["full_url"] = r.FullUrl };
            if (detail.Trim().Equals("tree", StringComparison.OrdinalIgnoreCase))
                o["tree"] = Node(FhirTree.Resource(f.Document, r, FhirLibrary.Of(f)), 12);
            else
            {
                var text = Bundles.Json(r.Json);
                if (text.Length > RawLimit) throw new ArgumentException($"That resource is {text.Length:N0} characters; ask for detail \"tree\", or use fhirpath for the parts you need.");
                o["json"] = r.Json.DeepClone();
            }
            return o;
        }, cancel);

    internal const int RawLimit = 60_000;

    // ───────────────────────────── search and FHIRPath ─────────────────────────────

    [McpServerTool(Name = "search", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Searches the files the way a FHIR server does, with R4's own search parameters: Patient?family=smith&birthdate=ge1970, Observation?code=http://loinc.org|4548-4&date=ge2026-01&_sort=-date, Condition?clinical-status=active&subject.name=smith (chained), Encounter?patient=Patient/p1&_revinclude=Observation:encounter, MedicationRequest?status:not=active, Observation?value-quantity=gt7|http://unitsofmeasure.org|%. Prefixes eq ne lt gt le ge sa eb ap; modifiers :exact :contains :missing :not :text and a type on references. Or plain words, found anywhere in the resources. Each hit with where it matched.")]
    public Task<string> SearchFiles(
        [Description("The search: Type?param=value&…, just a type, or words.")] string query,
        [Description(FilesHelp)] List<string>? files = null,
        CancellationToken cancel = default) =>
        Read("searched", lens =>
        {
            var lib = new FhirLibrary(LoadAll(files, lens));
            var result = Search.Run(lib, FhirQuery.Parse(query), MaxResults);
            return new JsonObject
            {
                ["query"] = query,
                ["matches"] = result.Matches,
                ["included"] = result.Hits.Count - result.Matches,
                ["more"] = result.More ? true : null,
                ["notes"] = result.Notes.Count > 0 ? new JsonArray(result.Notes.Select(n => (JsonNode)n).ToArray()) : null,
                ["hits"] = new JsonArray(result.Hits.Select(h =>
                {
                    var b = Brief(h.Item.Resource);
                    b["file"] = h.Item.File.Path;
                    b["matched"] = h.Path;
                    b["value"] = h.Value;
                    if (h.Included) b["included"] = true;
                    return (JsonNode)b;
                }).ToArray()),
            };
        }, cancel);

    [McpServerTool(Name = "fhirpath", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Evaluates a FHIRPath expression (the expression language FHIR's search parameters and invariants are written in) on one resource, or on every resource of a file: name.where(use='official').family, Observation.value.ofType(Quantity).value > 7, subject.resolve().birthDate, code.coding.where(system='http://loinc.org').code, descendants().ofType(Reference).reference. resolve() follows references among the working folder's files; %resource is the resource. Returns each result with its path and type.")]
    public Task<string> EvaluateFhirPath(
        [Description("The FHIRPath expression.")] string expression,
        [Description(FileHelp)] string file,
        [Description("One resource (its number, Type/id or a type). Default: every resource in the file, each on its own.")] string? resource = null,
        CancellationToken cancel = default) =>
        Read("evaluated FHIRPath", lens =>
        {
            var f = Load(file, lens);
            var lib = new FhirLibrary(LoadAll(null, lens).Where(x => x.Path != f.Path).Prepend(f));
            var engine = new FhirPathEngine(lib);
            var expr = FhirPathEngine.Compile(expression);
            var targets = resource is { Length: > 0 } ? [f.Document.Find(resource)] : f.Resources.ToList();
            var results = new JsonArray();
            var count = 0;
            foreach (var r in targets)
            {
                var items = engine.Evaluate(AVAFHIRExplorer.Core.FhirPath.Node.Of(r), expr);
                if (items.Count == 0 && targets.Count > 1) continue;
                results.Add(new JsonObject
                {
                    ["resource"] = $"{r.Number}. {r.Reference}",
                    ["result"] = new JsonArray(items.Take(100).Select(n => (JsonNode)new JsonObject { ["path"] = n.Path.Length > 0 ? n.Path : null, ["type"] = n.Type, ["value"] = n.Value != null ? n.Text : n.Json?.DeepClone() }).ToArray()),
                });
                count += items.Count;
                if (results.Count >= MaxResults) break;
            }
            return new JsonObject { ["expression"] = expression, ["resources"] = targets.Count, ["items"] = count, ["results"] = results };
        }, cancel);

    // ───────────────────────────── validation ─────────────────────────────

    [McpServerTool(Name = "validate", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Checks a file against the FHIR R4 definitions: unknown elements, arrays where one value belongs (and the other way round), missing required elements, values in the wrong format (dates, ids, codes, numbers, booleans), codes outside a required value set, references to the wrong type or to nothing open, empty elements, Bundle rules (unique fullUrls, requests in transactions), and the specification's own invariants (pat-1, obs-6, per-1…). Each problem with its severity, resource, path and what's wrong.")]
    public Task<string> Validate(
        [Description(FileHelp)] string file,
        [Description("Just one resource (number, Type/id or type). Optional.")] string? resource = null,
        CancellationToken cancel = default) =>
        Read("validated", lens =>
        {
            var f = Load(file, lens);
            var lib = new FhirLibrary(LoadAll(null, lens).Where(x => x.Path != f.Path).Prepend(f));
            var problems = resource is { Length: > 0 } ? Validator.Check(f.Document.Find(resource), lib) : Validator.Check(f, lib);
            return new JsonObject
            {
                ["file"] = file,
                ["errors"] = problems.Count(p => p.Severity == Severity.Error),
                ["warnings"] = problems.Count(p => p.Severity == Severity.Warning),
                ["problems"] = new JsonArray(problems.Take(MaxResults).Select(p => (JsonNode)new JsonObject
                {
                    ["severity"] = p.SeverityName,
                    ["resource"] = p.Resource,
                    ["path"] = p.Location,
                    ["problem"] = p.Text,
                    ["code"] = p.Code,
                }).ToArray()),
            };
        }, cancel);

    // ───────────────────────────── patients ─────────────────────────────

    [McpServerTool(Name = "list_patients", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("The patients in the files: each Patient's reference, name, medical record number, and how many resources (in any file) are about them.")]
    public Task<string> ListPatients(
        [Description(FilesHelp)] List<string>? files = null,
        CancellationToken cancel = default) =>
        Read("listed the patients", lens =>
        {
            var lib = new FhirLibrary(LoadAll(files, lens));
            return new JsonObject
            {
                ["patients"] = new JsonArray(Chart.Patients(lib).Select(p => (JsonNode)new JsonObject
                {
                    ["patient"] = p.Reference, ["name"] = p.Name, ["mrn"] = p.Mrn, ["resources"] = p.Resources, ["file"] = p.Patient.File.Path,
                }).ToArray()),
            };
        }, cancel);

    private static PatientSeen FindPatient(FhirLibrary lib, string? patient)
    {
        var all = Chart.Patients(lib);
        if (string.IsNullOrWhiteSpace(patient))
            return all.OrderByDescending(x => x.Resources).FirstOrDefault() ?? throw new ArgumentException("There are no Patient resources in the files.");
        var p = patient.Trim();
        return all.FirstOrDefault(x => x.Reference == p || x.Reference == "Patient/" + p || x.Mrn == p)
            ?? all.FirstOrDefault(x => x.Name.Contains(p, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No patient \"{patient}\" in the files. list_patients shows them.");
    }

    [McpServerTool(Name = "patient_chart", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("A patient's chart from every file: demographics; problems, allergies, medications, immunizations, encounters, procedures, reports and other care, each with when and its status; and their results as trends (each test's values over time, its unit, reference range and the latest value, abnormal ones flagged).")]
    public Task<string> PatientChart(
        [Description(PatientHelp)] string? patient = null,
        [Description(FilesHelp)] List<string>? files = null,
        CancellationToken cancel = default) =>
        Read("read a chart", lens =>
        {
            var lib = new FhirLibrary(LoadAll(files, lens));
            var c = Chart.Build(lib, FindPatient(lib, patient).Patient);
            var o = new JsonObject
            {
                ["patient"] = c.Patient.Resource.Reference,
                ["demographics"] = new JsonObject(c.Demographics.Select(d => KeyValuePair.Create(d.Label.ToLowerInvariant(), (JsonNode?)d.Value))),
            };
            foreach (var section in PatientChartSections)
            {
                var rows = c.Section(section).ToList();
                if (rows.Count == 0) continue;
                o[section.ToLowerInvariant()] = new JsonArray(rows.Take(100).Select(r => (JsonNode)Row(r)).ToArray());
            }
            o["results"] = new JsonArray(c.Series.Select(s => (JsonNode)new JsonObject
            {
                ["test"] = s.Name, ["code"] = s.Code, ["unit"] = s.Unit, ["category"] = s.Category,
                ["range"] = s.Low != null || s.High != null ? $"{s.Low}–{s.High}" : null,
                ["latest"] = $"{s.Latest.Value} on {s.Latest.When:yyyy-MM-dd}{(s.Latest.Abnormal ? " (abnormal)" : "")}",
                ["values"] = new JsonArray(s.Points.Select(p => (JsonNode)$"{p.When:yyyy-MM-dd} {p.Value}{(p.Abnormal ? " !" : "")}").ToArray()),
            }).ToArray());
            return o;
        }, cancel);

    private static readonly string[] PatientChartSections = ["Problems", "Allergies", "Medications", "Immunizations", "Encounters", "Procedures", "Reports", "Care", "Other"];

    private static JsonObject Row(ChartRow r) => new()
    {
        ["when"] = r.Iso.Length > 0 ? r.Iso : null,
        ["what"] = r.What,
        ["detail"] = r.Detail.Length > 0 ? r.Detail : null,
        ["status"] = r.Status.Length > 0 ? r.Status : null,
        ["abnormal"] = r.Abnormal ? true : null,
        ["resource"] = r.Item.Resource.Reference,
        ["file"] = r.Item.File.Path,
    };

    [McpServerTool(Name = "patient_timeline", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Everything about a patient from every file, in time order: encounters, conditions, results (abnormal ones flagged), medications, immunizations, procedures, reports.")]
    public Task<string> PatientTimeline(
        [Description(PatientHelp)] string? patient = null,
        [Description("Only from this date (YYYY-MM-DD). Optional.")] string? from = null,
        [Description("Only up to this date (YYYY-MM-DD). Optional.")] string? to = null,
        CancellationToken cancel = default) =>
        Read("drew a timeline", lens =>
        {
            var lib = new FhirLibrary(LoadAll(null, lens));
            var c = Chart.Build(lib, FindPatient(lib, patient).Patient);
            DateTime? lo = from != null ? Search.Range(from)?.Lo ?? throw new ArgumentException($"from \"{from}\" isn't a date.") : null;
            DateTime? hi = to != null ? Search.Range(to)?.Hi ?? throw new ArgumentException($"to \"{to}\" isn't a date.") : null;
            var events = c.Timeline.Where(r => (lo == null || r.When >= lo) && (hi == null || r.When < hi)).ToList();
            return new JsonObject
            {
                ["patient"] = c.Patient.Resource.Reference,
                ["count"] = events.Count,
                ["events"] = new JsonArray(events.Take(MaxResults).Select(r => { var o = Row(r); o["section"] = r.Section; return (JsonNode)o; }).ToArray()),
            };
        }, cancel);

    // ───────────────────────────── references ─────────────────────────────

    [McpServerTool(Name = "references", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("A resource's place among the others: what it refers to (each reference's path, text and the resource it resolves to in the working folder, if any), and what refers to it from any file.")]
    public Task<string> GetReferences(
        [Description(FileHelp)] string file,
        [Description(ResourceHelp)] string resource = "1",
        CancellationToken cancel = default) =>
        Read("followed references", lens =>
        {
            var f = Load(file, lens);
            var lib = new FhirLibrary(LoadAll(null, lens).Where(x => x.Path != f.Path).Prepend(f));
            var item = new Located(f, f.Document.Find(resource));
            JsonNode Link(Link l, bool outgoing) => new JsonObject
            {
                ["path"] = l.Path,
                ["reference"] = l.Reference,
                ["resolves_to"] = outgoing ? l.To != null ? $"{l.To.File.Path} #{l.To.Resource.Number} {l.To.Resource.Label}" : null : $"{l.From.File.Path} #{l.From.Resource.Number} {l.From.Resource.Label}",
            };
            return new JsonObject
            {
                ["resource"] = $"{item.Resource.Number}. {item.Resource.Label}",
                ["refers_to"] = new JsonArray(References.From(lib, item).Select(l => Link(l, true)).ToArray()),
                ["referred_to_by"] = new JsonArray(References.To(lib, item).Take(MaxResults).Select(l => Link(l, false)).ToArray()),
            };
        }, cancel);

    [McpServerTool(Name = "find_broken_references", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("References in the files that don't lead to any resource in the working folder: each with the resource it's in and where. (References to full URLs on other servers are listed too, as they can't be followed here.)")]
    public Task<string> FindBrokenReferences(
        [Description(FilesHelp)] List<string>? files = null,
        CancellationToken cancel = default) =>
        Read("looked for broken references", lens =>
        {
            var lib = new FhirLibrary(LoadAll(files, lens));
            var broken = References.Dangling(lib);
            return new JsonObject
            {
                ["count"] = broken.Count,
                ["broken"] = new JsonArray(broken.Take(MaxResults).Select(l => (JsonNode)new JsonObject
                {
                    ["file"] = l.From.File.Path, ["resource"] = $"{l.From.Resource.Number}. {l.From.Resource.Reference}", ["path"] = l.Path, ["reference"] = l.Reference,
                }).ToArray()),
            };
        }, cancel);

    // ───────────────────────────── the definitions ─────────────────────────────

    [McpServerTool(Name = "describe_type", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("A FHIR R4 resource or data type as the specification defines it: what it is, what it's based on, and each element with its cardinality, type(s), a reference's target resources, what it means, and its required value set; and its invariants. Patient, Observation, HumanName, CodeableConcept, Quantity, Period…")]
    public Task<string> DescribeType(
        [Description("The resource or data type: Patient, Observation, HumanName.")] string type,
        CancellationToken cancel = default) =>
        Read("read the definitions", _ =>
        {
            var t = R4.Type(type.Trim()) ?? throw new ArgumentException($"\"{type}\" isn't a FHIR R4 resource or data type.");
            return new JsonObject
            {
                ["type"] = t.Name,
                ["kind"] = t.Kind,
                ["based_on"] = t.Base,
                ["abstract"] = t.Abstract ? true : null,
                ["description"] = t.Description,
                ["elements"] = new JsonArray(t.Elements.Where(e => !e.Path.EndsWith(".id", StringComparison.Ordinal) && !e.Path.EndsWith("xtension", StringComparison.Ordinal)).Select(e => (JsonNode)new JsonObject
                {
                    ["path"] = e.Path, ["cardinality"] = e.Cardinality, ["type"] = e.TypeText, ["short"] = e.Short, ["value_set"] = e.Binding,
                }).ToArray()),
                ["invariants"] = Invariants(t) is { Count: > 0 } rules ? new JsonArray(rules.Select(r => (JsonNode)r).ToArray()) : null,
            };
        }, cancel);

    /// <summary>A type's invariants: its own, and its elements' (pat-1 is on Patient.contact), each with where it applies.</summary>
    private static List<string> Invariants(TypeDef t) =>
        [.. t.Rules.Select(r => $"{r.Key}: {r.Human} ({r.Expression})"),
         .. t.Elements.SelectMany(e => e.Rules.Select(r => $"{r.Key} (on {e.Path}): {r.Human} ({r.Expression})"))];

    [McpServerTool(Name = "describe_element", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("One element's definition: Patient.gender, Observation.value[x], Encounter.status, Patient.contact.relationship. Its cardinality, types, meaning, invariants, and the codes of its required value set when it has one.")]
    public Task<string> DescribeElement(
        [Description("The element's path, Resource.element.child (Patient.contact.name, Observation.code).")] string path,
        CancellationToken cancel = default) =>
        Read("read the definitions", _ =>
        {
            var p = path.Trim();
            var e = Element(p) ?? throw new ArgumentException($"FHIR R4 has no element {path}. describe_type lists a type's elements.");
            return new JsonObject
            {
                ["path"] = e.Path,
                ["cardinality"] = e.Cardinality,
                ["type"] = e.TypeText,
                ["short"] = e.Short,
                ["value_set"] = e.Binding,
                ["codes"] = R4.ValueSet(e.Binding) is { } codes ? new JsonArray(codes.Take(200).Select(c => (JsonNode)$"{c.Code}: {c.Display}").ToArray()) : null,
                ["invariants"] = e.Rules.Count > 0 ? new JsonArray(e.Rules.Select(r => (JsonNode)$"{r.Key}: {r.Human} ({r.Expression})").ToArray()) : null,
            };
        }, cancel);

    /// <summary>An element by its path, following data types: "Patient.name.family" reaches HumanName.family.</summary>
    private static ElementDef? Element(string path)
    {
        var parts = path.Split('.');
        if (R4.Type(parts[0]) is not { } t) return null;
        if (t.ByPath.TryGetValue(path, out var direct)) return direct;
        Position? at = new Position(t, t.Name);
        ElementDef? found = null;
        foreach (var name in parts[1..])
        {
            if (at is not { } a) return null;
            var n = name.EndsWith("[x]", StringComparison.Ordinal) ? name[..^3] : name;
            var hit = R4.Child(a, n) ?? a.Type.ChildrenOf(a.Path).Where(c => c.BaseName == n).Select(c => ((ElementDef, string)?)(c, c.TypeCodes.First())).FirstOrDefault();
            if (hit is not { } h) return null;
            found = h.Item1;
            at = R4.Into(a, h.Item1, h.Item2);
        }
        return found;
    }

    [McpServerTool(Name = "list_search_parameters", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("A resource type's R4 search parameters, for writing searches: each name, type (token, string, date, reference, quantity, number, uri, composite, special), its FHIRPath expression, and a reference's target types. The ones every resource has (_id, _lastUpdated, _profile…) are included.")]
    public Task<string> ListSearchParameters(
        [Description("The resource type: Observation.")] string type,
        CancellationToken cancel = default) =>
        Read("read the search parameters", _ =>
        {
            if (!R4.IsResource(type.Trim())) throw new ArgumentException($"\"{type}\" isn't a FHIR R4 resource type.");
            return new JsonObject
            {
                ["type"] = type.Trim(),
                ["parameters"] = new JsonArray(R4.SearchParams(type.Trim()).Select(p => (JsonNode)new JsonObject
                {
                    ["name"] = p.Name, ["type"] = p.Type, ["expression"] = p.Expression.Length > 0 ? Narrow(p.Expression, type.Trim()) : null,
                    ["targets"] = p.Targets.Count > 0 ? string.Join(", ", p.Targets) : null,
                }).ToArray()),
            };
        }, cancel);

    /// <summary>A shared search expression ("Patient.name | Practitioner.name") cut down to the type's own branches.</summary>
    private static string Narrow(string expression, string type)
    {
        var parts = expression.Split(" | ").Where(p => p.StartsWith(type + ".", StringComparison.Ordinal) || p.StartsWith("(" + type + ".", StringComparison.Ordinal) || !char.IsUpper(p.TrimStart('(')[0])).ToList();
        return parts.Count > 0 ? string.Join(" | ", parts) : expression;
    }

    // ───────────────────────────── the server ─────────────────────────────

    private async Task<FhirClient> Server(CancellationToken cancel) =>
        await Run("checked the server", s => s.Server, cancel).ConfigureAwait(false)
        ?? throw new McpException("No FHIR server is connected. The person connects one in the window (Server › Connect…), or starts the MCP server with --server URL.");

    [McpServerTool(Name = "server_info", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = true)]
    [Description("The connected FHIR server: its address, software, FHIR version, and each resource type it serves with its interactions and search parameters (from its CapabilityStatement).")]
    public async Task<string> ServerInfo(CancellationToken cancel = default)
    {
        var client = await Server(cancel).ConfigureAwait(false);
        try
        {
            var info = FhirClient.Describe(await client.CapabilitiesAsync(cancel).ConfigureAwait(false));
            await Run("read the server's capabilities", _ => true, cancel).ConfigureAwait(false);
            return new JsonObject
            {
                ["server"] = client.Base.ToString(),
                ["software"] = info.Software,
                ["fhir_version"] = info.FhirVersion,
                ["resources"] = new JsonArray(info.Resources.Select(r => (JsonNode)new JsonObject
                {
                    ["type"] = r.Type, ["interactions"] = string.Join(", ", r.Interactions), ["search_params"] = string.Join(", ", r.SearchParams),
                }).ToArray()),
            }.ToJsonString(Json.Options);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    [McpServerTool(Name = "server_search", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = true)]
    [Description("Reads from the connected FHIR server (GET only: it never changes the server): a search (Patient?family=smith&_count=20), a read (Patient/123), a history (Patient/123/_history) or $everything (Patient/123/$everything). Returns the resources found, de-identified like everything else unless the person allows real values; follows next links up to pages. With save_as it also writes what came back as a new FHIR Bundle in the working folder, for the other tools to work on.")]
    public async Task<string> ServerSearch(
        [Description("The request, relative to the server: Patient?name=smith, Observation?patient=123&code=4548-4, Patient/123/$everything.")] string request,
        [Description("How many pages to follow, 1 to 10. Default 1.")] int pages = 1,
        [Description("A new file to save the results to, relative to the working folder (\"server/smith.json\"). Optional.")] string? save_as = null,
        CancellationToken cancel = default)
    {
        if (pages is < 1 or > 10) throw new McpException("pages is from 1 to 10.");
        var client = await Server(cancel).ConfigureAwait(false);
        var lens = await Lens(cancel).ConfigureAwait(false);
        try
        {
            string? full = null;
            if (save_as is { Length: > 0 })
            {
                full = _files.Resolve(save_as, "Server results", [".json"]);
                _files.CheckWritable(full);
            }
            var page = await client.SearchAsync(request, lens, cancel).ConfigureAwait(false);
            var all = page.Resources.ToList();
            var fetched = 1;
            while (fetched < pages && await client.NextAsync(page, lens, cancel).ConfigureAwait(false) is { } next)
            {
                page = next;
                all.AddRange(next.Resources);
                fetched++;
            }
            if (full != null)
            {
                await File.WriteAllTextAsync(full, Bundles.Json(Bundles.Make(all)), cancel).ConfigureAwait(false);
                _files.Wrote(full);
            }
            await Run($"read {FhirFile.ServerName(client.UrlOf(request).ToString())} from the server", _ => true, cancel).ConfigureAwait(false);
            return new JsonObject
            {
                ["request"] = client.UrlOf(request).ToString(),
                ["pages"] = fetched,
                ["total"] = page.Document.Total,
                ["more"] = page.ServerNext != null ? true : null,
                ["count"] = all.Count,
                ["resources"] = new JsonArray(all.Take(MaxResults).Select(r => (JsonNode)Brief(r)).ToArray()),
                ["saved"] = full != null ? _files.Relative(full) : null,
                ["deidentified"] = lens != null,
            }.ToJsonString(Json.Options);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    // ───────────────────────────── the view ─────────────────────────────

    [McpServerTool(Name = "render_view", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("A picture of a resource as the window shows it: the tree of elements with their definitions beside the raw JSON, with the element at path highlighted. Use it to show the person a place in a resource.")]
    public async Task<CallToolResult> RenderView(
        [Description(FileHelp)] string file,
        [Description(ResourceHelp)] string resource = "1",
        [Description("The element to highlight, within the resource: name[0].family, valueQuantity.value. Optional.")] string? path = null,
        [Description("Scale, from 0.5 to 2. Default 1.")] double scale = 1,
        CancellationToken cancel = default)
    {
        if (scale is < 0.5 or > 2) throw new McpException("scale is from 0.5 to 2.");
        var lens = await Lens(cancel).ConfigureAwait(false);
        ViewPicture view;
        try
        {
            view = await Task.Run(() =>
            {
                var f = Load(file, lens);
                return Picture(f, f.Document.Find(resource).Number, path, lens != null);
            }, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
        var png = await Run("looked at a resource", _ => host.Painter.Picture(view, scale), cancel).ConfigureAwait(false);
        var note = $"{view.Title}{(view.Selected != null ? $"; highlighted {view.Selected}" : "")}{(lens != null ? " (de-identified)" : "")}";
        return new CallToolResult { Content = [ImageContentBlock.FromBytes(png, "image/png"), new TextContentBlock { Text = note }] };
    }

    /// <summary>What render_view draws: a resource's tree and the file's text, with the element at path highlighted.</summary>
    internal static ViewPicture Picture(FhirFile f, int resource, string? path, bool deidentified)
    {
        var notes = new List<string>();
        if (deidentified) notes.Add("De-identified: names, identifiers, addresses, phone numbers and dates are stand-ins.");
        var r = f.Resource(resource);
        var tree = FhirTree.Resource(f.Document, r, FhirLibrary.Of(f));
        TreeNode? node = null;
        if (path is { Length: > 0 })
            node = tree.Flatten().FirstOrDefault(n => n.Path == $"{r.Reference}:{path.Trim()}") ?? throw new ArgumentException($"{r.Reference} has nothing at {path}.");
        return new ViewPicture($"{f.Path} · {r.Number}. {r.Label}", [tree], f.Document.Text, node?.Start ?? tree.Start, node?.Length ?? tree.Length, node?.Path, notes);
    }

    [McpServerTool(Name = "get_view", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("What the person is looking at in the window: the files open there (and server results), the file and resource selected, and the element selected in the tree with its value. Files outside the working folder are named but not read.")]
    public async Task<string> GetView(CancellationToken cancel = default)
    {
        var (view, real) = await Run("looked at the view", s => (s.View, s.SeeRealValues), cancel).ConfigureAwait(false);
        var lens = real ? null : host.Deidentifier;
        try
        {
            return await Task.Run(() =>
            {
                var o = new JsonObject
                {
                    ["live"] = host.Live,
                    ["deidentified"] = lens != null,
                    ["open_files"] = new JsonArray(view.Files.Select(f => (JsonNode)Shown(f, lens != null)).ToArray()),
                };
                if (view.File is { } file)
                {
                    o["file"] = Shown(file, lens != null);
                    o["resource"] = view.Resource;
                    o["path"] = view.Path;
                    if (InRoot(file) && view.Resource > 0)
                    {
                        var f = Load(_files.Relative(file), lens);
                        if (view.Resource <= f.Resources.Count)
                        {
                            var r = f.Resource(view.Resource);
                            o["resource_label"] = r.Label;
                            if (view.Path is { Length: > 0 } p && FhirTree.Select(r, p.Contains(':', StringComparison.Ordinal) ? p[(p.IndexOf(':') + 1)..] : p) is JsonValue v)
                                o["value"] = v.ToString();
                        }
                    }
                    if (!InRoot(file)) o["note"] = "The selected file is outside the working folder (or is a server result), so agents can't read it there. Ask the person to set AI › Working Folder, or use server_search.";
                }
                else o["note"] = host.Live ? "Nothing is selected in the window." : "There's no window (this is the headless server); show_in_view remembers a view for render_view and checkpoints.";
                return o.ToJsonString(Json.Options);
            }, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    [McpServerTool(Name = "show_in_view", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Opens a file in the window (if it isn't open) and selects a resource and an element in its tree, so the person sees what you're talking about, highlighted in the raw text. Changes only what the window shows.")]
    public async Task<string> ShowInView(
        [Description(FileHelp)] string file,
        [Description(ResourceHelp)] string resource = "1",
        [Description("The element to select, within the resource: name[0].family. Optional.")] string? path = null,
        CancellationToken cancel = default)
    {
        string full;
        int number;
        try
        {
            full = _files.Existing(file);
            var lens = await Lens(cancel).ConfigureAwait(false);
            var f = await Task.Run(() => Load(file, lens), cancel).ConfigureAwait(false);
            var r = f.Document.Find(resource);
            number = r.Number;
            if (path is { Length: > 0 } && FhirTree.Select(r, path.Trim()) is null) throw new ArgumentException($"{r.Reference} has nothing at {path}.");
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
        return await Run("showed a resource", s =>
        {
            var files = s.View.Files.Contains(full) ? s.View.Files : [.. s.View.Files, full];
            s.Show(new ViewState(files, full, number, Blank(path)));
            return new JsonObject { ["shown"] = file, ["resource"] = number, ["path"] = Blank(path), ["live"] = host.Live }.ToJsonString(Json.Options);
        }, cancel).ConfigureAwait(false);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>The de-identifier to read through: the session's, unless the person lets agents see real values.</summary>
    private async Task<Deidentifier?> Lens(CancellationToken cancel) =>
        await Run("read the settings", s => s.SeeRealValues, cancel).ConfigureAwait(false) ? null : host.Deidentifier;

    /// <summary>Loads a file from the working folder, through the lens.</summary>
    internal FhirFile Load(string file, Deidentifier? lens)
    {
        var full = _files.Existing(file);
        if (new FileInfo(full).Length > 100_000_000) throw new IOException($"{file} is too big to read here (over 100 MB).");
        return FhirFile.Load(full, lens, _files.Relative(full));
    }

    /// <summary>The files named, or every FHIR file in the working folder.</summary>
    private List<FhirFile> LoadAll(List<string>? files, Deidentifier? lens)
    {
        var names = files is { Count: > 0 } ? files : _files.List(null).Files.ToList();
        var list = new List<FhirFile>();
        foreach (var n in names)
        {
            try
            {
                list.Add(Load(n, lens));
            }
            catch (FormatException) when (files is not { Count: > 0 })
            {
                // A file that looked like FHIR but isn't: skipped in a sweep of the folder.
            }
        }
        return list;
    }

    private bool InRoot(string full) => full.StartsWith(_files.Root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private string Shown(string full, bool deidentified = true) =>
        full.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? deidentified ? "a FHIR server result (its address is hidden while values are de-identified)" : full + " (a FHIR server result)"
        : InRoot(full) ? _files.Relative(full) : Path.GetFileName(full) + " (outside the working folder)";

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>A tree node as JSON, down to <paramref name="depth"/> levels.</summary>
    internal static JsonObject Node(TreeNode n, int depth)
    {
        var name = n.Label.Contains("  ", StringComparison.Ordinal) ? n.Label[(n.Label.IndexOf("  ", StringComparison.Ordinal) + 2)..] : n.Label;
        var o = new JsonObject { ["path"] = n.Path, ["name"] = name };
        if (n.Value is { } v) o["value"] = v;
        if (n.Definition is { } d) o["definition"] = d;
        if (depth > 1 && n.Children.Count > 0) o["children"] = new JsonArray(n.Children.Select(c => (JsonNode)Node(c, depth - 1)).ToArray());
        else if (n.Children.Count > 0) o["parts"] = n.Children.Count;
        return o;
    }

    /// <summary>Runs a call that reads files (off the window's thread) and answers in JSON, saying whether it was de-identified.</summary>
    private async Task<string> Read(string action, Func<Deidentifier?, JsonObject> work, CancellationToken cancel)
    {
        var lens = await Lens(cancel).ConfigureAwait(false);
        try
        {
            var result = await Task.Run(() => work(lens), cancel).ConfigureAwait(false);
            result["deidentified"] = lens != null;
            await Run(action, _ => true, cancel).ConfigureAwait(false);
            return result.ToJsonString(Json.Options);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    private async Task<T> Run<T>(string action, Func<IExplorerSession, T> work, CancellationToken cancel)
    {
        try
        {
            return await host.RunAsync(action, work, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not McpException and not OperationCanceledException)
        {
            throw new McpException(Explain(e), e);
        }
    }

    internal static string Explain(Exception e) => e switch
    {
        ArgumentException or InvalidOperationException or FormatException or NotSupportedException or IOException
            or UnauthorizedAccessException or ExplorerBusyException or JsonException or KeyNotFoundException
            or FhirPathException or FhirServerException or HttpRequestException => e.Message,
        TaskCanceledException => "The server didn't answer in time.",
        _ => $"Something went wrong ({e.GetType().Name}): {e.Message}",
    };
}
