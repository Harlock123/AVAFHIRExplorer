using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Fhir;

namespace AVAFHIRExplorer;

/// <summary>The commands that write new files: conversions, Bundles merged and split, de-identified copies and exports.</summary>
public sealed partial class MainWindow
{
    private string Suggest(string suffix, string extension)
    {
        var name = _file != null ? Path.GetFileNameWithoutExtension(_file.Origin == Origin.Server ? Safe(_file.Name) : _file.Name) : "export";
        return name + suffix + extension;
    }

    private static string Safe(string name) => string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')).Trim('-');

    /// <summary>Save As JSON, XML or NDJSON: the file (or server result) in another FHIR format.</summary>
    public async Task ConvertCurrent(string format)
    {
        if (_file == null) { Say("Open a file first."); return; }
        var extension = format == "ndjson" ? ".ndjson" : "." + format;
        var target = await PickSaveFile($"Save as {format.ToUpperInvariant()}", Suggest(_file.Format.ToString().Equals(format, StringComparison.OrdinalIgnoreCase) ? "-copy" : "", extension));
        if (target == null) return;
        if (Path.GetFullPath(target) == _file.Path) { Say("Choose another name: the original is never written over."); return; }
        try
        {
            var text = format switch
            {
                "xml" => FhirXml.FromJson(_file.Document.Root),
                "ndjson" => Bundles.Ndjson(_file.Resources),
                _ => Bundles.Json(_file.Document.Root),
            };
            await File.WriteAllTextAsync(target, text);
            Open(target);
            Say($"Saved {_file.Resources.Count} resource{(_file.Resources.Count == 1 ? "" : "s")} as {format.ToUpperInvariant()}: {Path.GetFileName(target)}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Say($"Couldn't save it: {e.Message}");
        }
    }

    /// <summary>Save Resource: the resource on show, on its own, as JSON or XML.</summary>
    public async Task SaveResource()
    {
        if (Current is not { } r) { Say("Select a resource first."); return; }
        var target = await PickSaveFile("Save the resource (.json or .xml)", Bundles.FileName(r));
        if (target == null) return;
        var text = target.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? FhirXml.FromJson((System.Text.Json.Nodes.JsonObject)r.Json) : Bundles.Json(r.Json);
        await File.WriteAllTextAsync(target, text);
        Say($"Saved {r.Reference} as {Path.GetFileName(target)}.");
    }

    /// <summary>Merge: every resource of the open files (and server results) in one collection Bundle.</summary>
    public async Task MergeOpen()
    {
        var resources = _open.SelectMany(f => f.Resources).ToList();
        if (resources.Count == 0) { Say("Open some files first: Merge puts all their resources in one Bundle."); return; }
        var target = await PickSaveFile("Save the merged Bundle", "merged.json");
        if (target == null) return;
        var bundle = Bundles.Make(resources);
        await File.WriteAllTextAsync(target, target.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? FhirXml.FromJson(bundle) : Bundles.Json(bundle));
        Open(target);
        Say($"Merged {resources.Count} resources from {_open.Count - 1} source{(_open.Count == 2 ? "" : "s")} into {Path.GetFileName(target)}.");
    }

    /// <summary>Split: each resource of the current Bundle or NDJSON file as a file of its own in a folder.</summary>
    public async Task SplitCurrent()
    {
        if (_file == null) { Say("Open a Bundle first."); return; }
        var folder = await PickFolder("Choose an empty folder for the resources");
        if (folder == null) return;
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) { Say("Choose an empty folder: Split never writes over files."); return; }
        Directory.CreateDirectory(folder);
        var n = 0;
        foreach (var r in _file.Resources)
        {
            var target = Path.Combine(folder, Bundles.FileName(r));
            if (File.Exists(target)) target = Path.Combine(folder, Bundles.FileName(r).Replace(".json", $"-{r.Number}.json", StringComparison.Ordinal));
            await File.WriteAllTextAsync(target, Bundles.Json(r.Json));
            n++;
        }
        Say($"Wrote {n} resource file{(n == 1 ? "" : "s")} to {folder}.");
    }

    /// <summary>De-identify…: writes a de-identified copy of the current file and opens it. Never writes over the original.</summary>
    public async Task DeidentifyCurrent()
    {
        if (_file == null) { Say("Open a file first."); return; }
        var target = await PickSaveFile("Save a de-identified copy", Suggest("-deidentified", _file.Format == FhirFormat.Ndjson ? ".ndjson" : ".json"));
        if (target == null) return;
        if (Path.GetFullPath(target) == _file.Path) { Say("Choose another name: the original is never written over."); return; }
        try
        {
            var result = _deidentifier.Apply(_file.Origin == Origin.Server || _file.Format == FhirFormat.Xml ? Bundles.Json(_file.Document.Root) : _file.Text);
            await File.WriteAllTextAsync(target, result.Text);
            Open(target);
            Say($"De-identified copy saved as {Path.GetFileName(target)}: replaced {result.Summary}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Say($"Couldn't de-identify it: {e.Message}");
        }
    }

    private async Task ExportTable(string title, string suggested, ExportTable table)
    {
        if (table.Rows.Count == 0) { Say("There's nothing to export there yet."); return; }
        var target = await PickSaveFile(title, suggested);
        if (target == null) return;
        if (!Export.TableExtensions.Contains(Path.GetExtension(target).ToLowerInvariant())) target += ".csv";
        Export.Write(target, table);
        Say($"Exported {table.Rows.Count} rows to {Path.GetFileName(target)}.");
    }

    public Task ExportTree() => _root == null ? Task.CompletedTask : ExportTable("Export the tree (.csv or .xlsx)", Suggest("-tree", ".xlsx"), Export.Tree(Current!.Reference, [_root]));

    public Task ExportChart() => CurrentChart == null ? Task.CompletedTask : ExportTable("Export the chart (.csv or .xlsx)", "chart.xlsx", Export.Chart(CurrentChart));

    public Task ExportSearch() => ExportTable("Export the search results (.csv or .xlsx)", "search.xlsx", Export.Hits(_hits));

    public Task ExportProblems() => ExportTable("Export the problems (.csv or .xlsx)", "problems.xlsx", Export.Problems(Problems.Select(p => (p.File.Name, p.Problem))));
}
