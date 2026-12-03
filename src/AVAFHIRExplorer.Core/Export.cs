using System.Text;
using System.Globalization;

namespace AVAFHIRExplorer.Core;

/// <summary>A table to export: column headings and rows of text.</summary>
public sealed record ExportTable(string Title, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>Writing the tree, search results, a patient's chart and results, problems and FHIRPath results to .csv or .xlsx.</summary>
public static class Export
{
    public static readonly string[] TableExtensions = [".csv", ".xlsx"];

    public static void Write(string path, ExportTable table)
    {
        if (Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            using var book = new ClosedXML.Excel.XLWorkbook();
            var name = new string(table.Title.Where(c => !"[]:*?/\\".Contains(c)).ToArray());
            var sheet = book.Worksheets.Add(name.Length == 0 ? "Export" : name.Length > 31 ? name[..31] : name);
            for (var c = 0; c < table.Columns.Count; c++)
            {
                sheet.Cell(1, c + 1).Value = table.Columns[c];
                sheet.Cell(1, c + 1).Style.Font.Bold = true;
            }
            for (var r = 0; r < table.Rows.Count; r++)
                for (var c = 0; c < table.Rows[r].Count; c++)
                    sheet.Cell(r + 2, c + 1).Value = table.Rows[r][c];
            sheet.SheetView.FreezeRows(1);
            sheet.Columns().AdjustToContents(1, Math.Min(table.Rows.Count + 1, 200));
            book.SaveAs(path);
            return;
        }
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        w.WriteLine(string.Join(",", table.Columns.Select(Csv)));
        foreach (var row in table.Rows) w.WriteLine(string.Join(",", row.Select(Csv)));
    }

    private static string Csv(string v) =>
        v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;

    /// <summary>The tree as a table: one row per node, with its depth, path, name, value and definition.</summary>
    public static ExportTable Tree(string title, IEnumerable<TreeNode> roots)
    {
        var rows = new List<IReadOnlyList<string>>();
        void Add(TreeNode n, int depth)
        {
            var name = n.Label.Contains("  ") ? n.Label[(n.Label.IndexOf("  ", StringComparison.Ordinal) + 2)..] : n.Label;
            rows.Add([depth.ToString(System.Globalization.CultureInfo.InvariantCulture), n.Path, name, n.Value ?? "", n.Definition ?? ""]);
            foreach (var c in n.Children) Add(c, depth + 1);
        }
        foreach (var r in roots) Add(r, 0);
        return new ExportTable(title, ["Level", "Path", "Name", "Value", "Definition"], rows);
    }

    public static ExportTable Hits(IEnumerable<SearchHit> hits) => new("Search", ["File", "Resource", "Type", "Id", "Where", "Value", "Included"],
        hits.Select(h => (IReadOnlyList<string>)[h.Item.File.Name, N(h.Number), h.Item.Resource.Type, h.Item.Resource.Id ?? "", h.Path, h.Value, h.Included ? "yes" : ""]).ToList());

    public static ExportTable Chart(PatientChart c) => new("Chart", ["Section", "When", "What", "Detail", "Status", "Abnormal", "Resource"],
        c.Rows.Select(r => (IReadOnlyList<string>)[r.Section, r.Iso, r.What, r.Detail, r.Status, r.Abnormal ? "yes" : "", r.Item.Resource.Reference]).ToList());

    public static ExportTable Results(IEnumerable<Series> series) => new("Results", ["Test", "Code", "When", "Value", "Unit", "Low", "High", "Abnormal"],
        series.SelectMany(s => s.Points.Select(p => (IReadOnlyList<string>)[s.Name, s.Code, p.When.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), p.Value.ToString(CultureInfo.InvariantCulture), s.Unit,
            s.Low?.ToString(CultureInfo.InvariantCulture) ?? "", s.High?.ToString(CultureInfo.InvariantCulture) ?? "", p.Abnormal ? "yes" : ""])).ToList());

    public static ExportTable Problems(IEnumerable<(string File, Problem Problem)> problems) => new("Problems", ["File", "Resource", "Severity", "Location", "Code", "Problem"],
        problems.Select(p => (IReadOnlyList<string>)[p.File, N(p.Problem.Resource), p.Problem.SeverityName, p.Problem.Location, p.Problem.Code, p.Problem.Text]).ToList());

    /// <summary>FHIRPath results: one row per item, with its path, type and value.</summary>
    public static ExportTable Evaluated(string expression, IEnumerable<(string Resource, FhirPath.Node Item)> rows) => new("FHIRPath", ["Resource", "Path", "Type", "Value"],
        rows.Select(r => (IReadOnlyList<string>)[r.Resource, r.Item.Path, r.Item.Type, r.Item.Text]).ToList());

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}
