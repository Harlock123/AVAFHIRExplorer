using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using AVAFHIRExplorer.Core;

namespace AVAFHIRExplorer;

/// <summary>
/// One test's results over time: the values as a line with a point each (out-of-range ones orange), the reference
/// range shaded behind, the test's name, unit and latest value above. Clicking a point raises <see cref="PointChosen"/>.
/// </summary>
public sealed class TrendChart : Control
{
    public Series? Series { get; set; }

    public event Action<SeriesPoint>? PointChosen;

    private readonly List<(Point At, SeriesPoint Point)> _drawn = [];
    private static readonly Typeface Face = new("Inter");
    private static readonly IPen Line = new Pen(Look.Accent, 2);
    private static readonly IPen Axis = new Pen(Look.Border, 1);

    public TrendChart()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        PointerPressed += (_, e) =>
        {
            var p = e.GetPosition(this);
            var near = _drawn.OrderBy(d => Distance(d.At, p)).FirstOrDefault();
            if (near.Point != null && Distance(near.At, p) < 14) PointChosen?.Invoke(near.Point);
        };
        PointerMoved += (_, e) =>
        {
            var p = e.GetPosition(this);
            var near = _drawn.OrderBy(d => Distance(d.At, p)).FirstOrDefault();
            ToolTip.SetTip(this, near.Point != null && Distance(near.At, p) < 14 ? $"{near.Point.When:yyyy-MM-dd}  {near.Point.Text}{(near.Point.Abnormal ? "  (out of range)" : "")}" : null);
        };
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static FormattedText Text(string s, double size, IBrush brush, FontWeight weight = FontWeight.Normal) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Face.FontFamily, FontStyle.Normal, weight), size, brush);

    public override void Render(DrawingContext g)
    {
        _drawn.Clear();
        var w = Bounds.Width;
        var h = Bounds.Height;
        g.FillRectangle(Look.Card, new Rect(0, 0, w, h), 6);
        if (Series is not { Points.Count: > 0 } s) return;
        var latest = s.Latest;
        g.DrawText(Text(s.Name.Length > 46 ? s.Name[..46] + "…" : s.Name, 12.5, Look.Text, FontWeight.Bold), new Point(10, 7));
        var latestText = Text($"{latest.Value.ToString(CultureInfo.InvariantCulture)} {s.Unit}", 13, latest.Abnormal ? Look.Warning : Look.Accent, FontWeight.Bold);
        g.DrawText(latestText, new Point(w - latestText.Width - 10, 6));
        var range = s.Low != null || s.High != null ? $"range {s.Low?.ToString(CultureInfo.InvariantCulture) ?? ""}–{s.High?.ToString(CultureInfo.InvariantCulture) ?? ""} {s.Unit}" : "no reference range";
        g.DrawText(Text($"{s.Code}  ·  {s.Points.Count} result{(s.Points.Count == 1 ? "" : "s")}  ·  {range}", 10.5, Look.Dim), new Point(10, 25));

        var plot = new Rect(44, 46, w - 58, h - 70);
        var values = s.Points.Select(p => (double)p.Value).ToList();
        if (s.Low is { } lo) values.Add((double)lo);
        if (s.High is { } hi) values.Add((double)hi);
        var min = values.Min();
        var max = values.Max();
        if (max - min < 1e-9) { min -= 1; max += 1; }
        var pad = (max - min) * 0.12;
        min -= pad;
        max += pad;
        var t0 = s.Points[0].When.Ticks;
        var t1 = s.Points[^1].When.Ticks;
        double X(DateTime t) => t1 == t0 ? plot.Center.X : plot.Left + (t.Ticks - t0) / (double)(t1 - t0) * plot.Width;
        double Y(double v) => plot.Bottom - (v - min) / (max - min) * plot.Height;

        if (s.Low != null || s.High != null)
        {
            var top = Y((double)(s.High ?? (decimal)max));
            var bottom = Y((double)(s.Low ?? (decimal)min));
            g.FillRectangle(Look.Band, new Rect(plot.Left, top, plot.Width, Math.Max(1, bottom - top)));
        }
        g.DrawLine(Axis, plot.BottomLeft, plot.BottomRight);
        g.DrawLine(Axis, plot.TopLeft, plot.BottomLeft);
        foreach (var v in new[] { min + pad, max - pad })
        {
            var label = Text(Round(v), 10, Look.Dim);
            g.DrawText(label, new Point(plot.Left - label.Width - 5, Y(v) - label.Height / 2));
        }
        var first = Text(s.Points[0].When.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 10, Look.Dim);
        g.DrawText(first, new Point(plot.Left, plot.Bottom + 4));
        if (s.Points.Count > 1)
        {
            var last = Text(s.Points[^1].When.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 10, Look.Dim);
            g.DrawText(last, new Point(plot.Right - last.Width, plot.Bottom + 4));
        }
        Point? before = null;
        foreach (var p in s.Points)
        {
            var at = new Point(X(p.When), Y((double)p.Value));
            if (before is { } b) g.DrawLine(Line, b, at);
            before = at;
        }
        foreach (var p in s.Points)
        {
            var at = new Point(X(p.When), Y((double)p.Value));
            g.DrawEllipse(p.Abnormal ? Look.Warning : Look.Accent, new Pen(Look.Card, 1.5), at, 4.5, 4.5);
            _drawn.Add((at, p));
        }
    }

    private static string Round(double v) => Math.Abs(v) >= 100 ? v.ToString("0", CultureInfo.InvariantCulture) : Math.Abs(v) >= 10 ? v.ToString("0.#", CultureInfo.InvariantCulture) : v.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>
/// A resource among the others: it in the middle, what refers to it on the left, what it refers to on the right, each
/// arrow labelled with the element that holds the reference. References that lead nowhere among the open files are
/// dashed boxes. Clicking a box raises <see cref="Chosen"/> (walk the graph); double-clicking, <see cref="Opened"/>.
/// </summary>
public sealed class ReferenceGraph : Control
{
    private Located? _center;
    private List<Link> _out = [];
    private List<Link> _in = [];
    private readonly List<(Rect Box, Located? Item)> _boxes = [];
    private static readonly Typeface Face = new("Inter");
    private const double BoxW = 250, BoxH = 46, Gap = 12, Side = 300;

    public event Action<Located>? Chosen;

    public Action<Located, string?>? Opened { get; set; }

    public IReadOnlyList<Link> Outgoing => _out;
    public IReadOnlyList<Link> Incoming => _in;

    public ReferenceGraph()
    {
        PointerPressed += (_, e) =>
        {
            var p = e.GetPosition(this);
            var hit = _boxes.FirstOrDefault(b => b.Box.Contains(p));
            if (hit.Item == null) return;
            if (e.ClickCount >= 2) Opened?.Invoke(hit.Item, null);
            else if (hit.Item != _center) Chosen?.Invoke(hit.Item);
        };
    }

    public void Show(Located? center, List<Link> outgoing, List<Link> incoming)
    {
        _center = center;
        // One box per distinct target (several elements can point at one resource): grouped, paths joined.
        _out = outgoing.Take(60).ToList();
        _in = incoming.Take(60).ToList();
        var rows = Math.Max(Math.Max(_out.Count, _in.Count), 1);
        Width = BoxW * 3 + Side * 2 - BoxW * 1 + 80;
        Height = Math.Max(320, rows * (BoxH + Gap) + 90);
        InvalidateVisual();
    }

    private static FormattedText Text(string s, double size, IBrush brush, FontWeight weight = FontWeight.Normal) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Face.FontFamily, FontStyle.Normal, weight), size, brush) { MaxTextWidth = BoxW - 16, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    public override void Render(DrawingContext g)
    {
        _boxes.Clear();
        g.FillRectangle(Look.Sheet, new Rect(Bounds.Size));
        if (_center is not { } c)
        {
            g.DrawText(Text("Select a resource to see what it refers to and what refers to it.", 13, Look.Dim), new Point(20, 20));
            return;
        }
        var midX = 40 + BoxW + Side / 2 + 20;
        var cx = midX;
        var cy = Math.Max(60, Bounds.Height / 2 - BoxH / 2);
        var centerBox = new Rect(cx, cy, BoxW, BoxH + 10);
        var leftX = 20.0;
        var rightX = cx + BoxW + Side / 2;
        g.DrawText(Text($"REFERRED TO BY ({_in.Count})", 11, Look.Heading), new Point(leftX, 14));
        g.DrawText(Text($"REFERS TO ({_out.Count})", 11, Look.Heading), new Point(rightX, 14));
        Column(g, _in, leftX, centerBox, incoming: true);
        Column(g, _out, rightX, centerBox, incoming: false);
        g.FillRectangle(Look.Highlight, centerBox, 6);
        g.DrawRectangle(new Pen(Look.Value, 1.5), centerBox, 6);
        g.DrawText(Text(c.Resource.Reference, 13, Look.HighlightText, FontWeight.Bold), new Point(cx + 8, cy + 6));
        g.DrawText(Text(FhirDescriptionsCaption(c), 11.5, Look.HighlightText), new Point(cx + 8, cy + 26));
        g.DrawText(Text(c.File.Name, 10, Look.Value), new Point(cx + 8, cy + 42));
        _boxes.Add((centerBox, c));
    }

    private static string FhirDescriptionsCaption(Located l) => Core.Fhir.FhirDescriptions.Caption(l.Resource) is { Length: > 0 } s ? s : l.Resource.Type;

    private void Column(DrawingContext g, List<Link> links, double x, Rect center, bool incoming)
    {
        var top = 40.0;
        var total = links.Count * (BoxH + Gap) - Gap;
        var y = Math.Max(top, center.Center.Y - total / 2);
        foreach (var l in links)
        {
            var target = incoming ? l.From : l.To;
            var box = new Rect(x, y, BoxW, BoxH);
            var from = incoming ? new Point(box.Right, box.Center.Y) : new Point(center.Right, center.Center.Y);
            var to = incoming ? new Point(center.Left, center.Center.Y) : new Point(box.Left, box.Center.Y);
            var pen = new Pen(target != null ? Look.Link : Look.Warning, 1.2, target != null ? null : new DashStyle([4, 3], 0));
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(from, false);
                var mid = (from.X + to.X) / 2;
                ctx.CubicBezierTo(new Point(mid, from.Y), new Point(mid, to.Y), to);
                ctx.EndFigure(false);
            }
            g.DrawGeometry(null, pen, geometry);
            var tip = to;
            g.DrawLine(pen, tip, new Point(tip.X - 7, tip.Y - 4));
            g.DrawLine(pen, tip, new Point(tip.X - 7, tip.Y + 4));
            g.FillRectangle(Look.Card, box, 5);
            g.DrawRectangle(new Pen(target != null ? Look.Border : Look.Warning, 1, target != null ? null : new DashStyle([4, 3], 0)), box, 5);
            if (target != null)
            {
                g.DrawText(Text(target.Resource.Reference, 12, Look.Text, FontWeight.Bold), new Point(x + 8, y + 5));
                g.DrawText(Text(FhirDescriptionsCaption(target), 10.5, Look.Dim), new Point(x + 8, y + 22));
            }
            else
            {
                g.DrawText(Text(l.Reference, 12, Look.Warning, FontWeight.Bold), new Point(x + 8, y + 5));
                g.DrawText(Text("not among the open files", 10.5, Look.Dim), new Point(x + 8, y + 22));
            }
            var path = Text(Path(l.Path), 10, Look.Link);
            var labelAt = incoming ? new Point(box.Right + 6, box.Center.Y - 14) : new Point(box.Left - path.Width - 10, box.Center.Y - 14);
            g.DrawText(path, labelAt);
            _boxes.Add((box, target));
            y += BoxH + Gap;
        }
    }

    private static string Path(string p)
    {
        var dot = p.IndexOf('.');
        var s = dot > 0 && char.IsUpper(p[0]) ? p[(dot + 1)..] : p;
        return s.Length > 26 ? s[..26] + "…" : s;
    }
}
