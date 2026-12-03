using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Definitions;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.FhirPath;
using AVAFHIRExplorer.Core.Server;

namespace AVAFHIRExplorer;

/// <summary>The tabs beside the resource: chart, references, FHIRPath, search, problems and the server.</summary>
public sealed partial class MainWindow
{
    public sealed record ChartRowItem(ChartRow Row, string Text);
    public sealed record HitRow(SearchHit Hit, string Text);
    public sealed record ProblemRow(FhirFile File, Problem Problem, string Text);
    public sealed record EvaluatedRow(Located Item, string? Path, string Text);
    public sealed record LinkRow(Link Link, string Text);

    public ComboBox PatientBox { get; } = new() { MinWidth = 420 };
    public SelectableTextBlock Demographics { get; } = new() { Foreground = Look.Text, FontSize = 13, TextWrapping = TextWrapping.Wrap };
    public ListBox ChartList { get; } = new() { Background = Look.Sheet };
    public WrapPanel Trends { get; } = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
    public ReferenceGraph Graph { get; } = new();
    public ListBox BrokenList { get; } = new() { Background = Look.Sheet };
    public TextBox FhirPathBox { get; } = new() { Watermark = "name.where(use = 'official').family    value.ofType(Quantity).value > 7    subject.resolve().birthDate", MinWidth = 520, FontFamily = Look.Mono };
    public ComboBox FhirPathScope { get; } = new() { ItemsSource = new[] { "This resource", "Every resource in this file", "Every open resource" }, SelectedIndex = 0 };
    public ListBox FhirPathResults { get; } = new() { Background = Look.Sheet };
    public TextBlock FhirPathCount { get; } = new() { Foreground = Look.Heading, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    public TextBox SearchBox { get; } = new() { Watermark = "Observation?code=http://loinc.org|4548-4&_sort=-date    Patient?birthdate=lt1970    Condition?subject.name=brightwater    or any words", MinWidth = 560, FontFamily = Look.Mono };
    public ListBox SearchResults { get; } = new() { Background = Look.Sheet };
    public TextBlock SearchCount { get; } = new() { Foreground = Look.Heading, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    public TextBlock SearchHelp { get; } = new() { Foreground = Look.Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6) };
    public ComboBox ProblemScope { get; } = new() { ItemsSource = new[] { "This file", "Every open file" }, SelectedIndex = 0 };
    public ListBox ProblemList { get; } = new() { Background = Look.Sheet };
    public TextBlock ProblemCount { get; } = new() { Foreground = Look.Heading, VerticalAlignment = VerticalAlignment.Center };
    public TextBox ServerUrl { get; } = new() { Watermark = "https://hapi.fhir.org/baseR4", MinWidth = 420 };
    public ComboBox ServerAuthKind { get; } = new() { ItemsSource = new[] { "No sign-in", "Bearer token", "User and password" }, SelectedIndex = 0 };
    public TextBox ServerToken { get; } = new() { Watermark = "token, or user", MinWidth = 200 };
    public TextBox ServerPassword { get; } = new() { Watermark = "password", PasswordChar = '•', MinWidth = 140, IsVisible = false };
    public TextBox ServerRequest { get; } = new() { Watermark = "Patient?name=smith&_count=20    Observation?patient=123&code=4548-4    Patient/123/$everything", MinWidth = 520, FontFamily = Look.Mono };
    public SelectableTextBlock ServerInfoText { get; } = new() { Foreground = Look.Text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10) };
    public Button NextPageButton { get; } = new() { Content = "Next Page", IsEnabled = false };

    private List<SearchHit> _hits = [];

    // ───────────────────────────── chart ─────────────────────────────

    private Control BuildChartPage()
    {
        PatientBox.ItemTemplate = new FuncDataTemplate<PatientSeen>((p, _) => new TextBlock { Text = p == null ? "" : $"{p.Name}   {(p.Mrn.Length > 0 ? "MRN " + p.Mrn + "   " : "")}{p.Reference}   ({p.Resources} resources)" });
        PatientBox.SelectionChanged += (_, _) => FillChart();
        ChartList.ItemTemplate = new FuncDataTemplate<ChartRowItem>((r, _) => r == null ? new TextBlock() : r.Row.When == null && r.Row.What.Length == 0
            ? new TextBlock { Text = r.Text, FontWeight = FontWeight.Bold, Foreground = Look.Accent, FontSize = 12, Margin = new Thickness(0, 8, 0, 2) }
            : new TextBlock { Text = r.Text, FontFamily = Look.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = r.Row.Abnormal ? Look.Warning : Look.Text });
        ChartList.DoubleTapped += (_, _) => { if (ChartList.SelectedItem is ChartRowItem { Row.What.Length: > 0 } r) GoTo(r.Row.Item); };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(10), Children = { new TextBlock { Text = "Patient", VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Heading }, PatientBox } };
        var left = new DockPanel();
        var demo = new Border { Child = Demographics, Background = Look.Card, Padding = new Thickness(12, 8), Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(demo, Dock.Top);
        left.Children.Add(demo);
        left.Children.Add(ChartList);
        var trendsTitle = new TextBlock { Text = "RESULTS OVER TIME   (shaded: reference range · orange: out of range · click a point to open it)", Foreground = Look.Heading, FontSize = 11, Margin = new Thickness(10, 6, 10, 0) };
        var right = new DockPanel();
        DockPanel.SetDock(trendsTitle, Dock.Top);
        right.Children.Add(trendsTitle);
        right.Children.Add(new ScrollViewer { Content = Trends });
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("5*,4,6*") };
        body.Children.Add(left);
        var split = new GridSplitter { Background = Look.Border, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(split, 1);
        body.Children.Add(split);
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        var page = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        page.Children.Add(bar);
        page.Children.Add(body);
        return page;
    }

    /// <summary>The chart on show, if a patient is chosen.</summary>
    public PatientChart? CurrentChart { get; private set; }

    private void RefreshPatients()
    {
        var keep = (PatientBox.SelectedItem as PatientSeen)?.Reference;
        var patients = Chart.Patients(Library);
        PatientBox.ItemsSource = patients;
        PatientBox.SelectedItem = patients.FirstOrDefault(p => p.Reference == keep) ?? patients.FirstOrDefault();
        FillChart();
    }

    /// <summary>Chooses a patient on the Chart tab by reference, MRN or name.</summary>
    public bool ChoosePatient(string which)
    {
        if (PatientBox.ItemsSource is not IEnumerable<PatientSeen> all) return false;
        var p = all.FirstOrDefault(x => x.Reference == which || x.Mrn == which) ?? all.FirstOrDefault(x => x.Name.Contains(which, StringComparison.OrdinalIgnoreCase));
        if (p == null) return false;
        PatientBox.SelectedItem = p;
        return true;
    }

    private void FillChart()
    {
        Trends.Children.Clear();
        if (PatientBox.SelectedItem is not PatientSeen p)
        {
            CurrentChart = null;
            ChartList.ItemsSource = null;
            Demographics.Text = _open.Count == 0 ? "" : "No Patient resources in the open files.";
            return;
        }
        var c = Chart.Build(Library, p.Patient);
        CurrentChart = c;
        Demographics.Text = string.Join("\n", c.Demographics.Select(d => $"{d.Label}: {d.Value}"));
        var rows = new List<ChartRowItem>();
        foreach (var section in PatientChart.Sections.Where(s => s != "Results"))
        {
            var list = c.Section(section).ToList();
            if (list.Count == 0) continue;
            rows.Add(new ChartRowItem(new ChartRow(section, null, "", "", "", "", false, p.Patient), $"{section.ToUpperInvariant()}  ({list.Count})"));
            rows.AddRange(list.Select(r => new ChartRowItem(r, $"{(r.Iso.Length > 0 ? r.Iso : "—"),-16} {r.What}{(r.Detail.Length > 0 ? "  · " + r.Detail : "")}{(r.Status.Length > 0 ? $"  [{r.Status}]" : "")}")));
        }
        var results = c.Section("Results").ToList();
        if (results.Count > 0)
        {
            rows.Add(new ChartRowItem(new ChartRow("Results", null, "", "", "", "", false, p.Patient), $"RESULTS  ({results.Count})"));
            rows.AddRange(results.OrderByDescending(r => r.When).Select(r => new ChartRowItem(r, $"{r.Iso,-16} {r.What}  {r.Detail}{(r.Abnormal ? "  !" : "")}")));
        }
        ChartList.ItemsSource = rows;
        foreach (var s in c.Series)
        {
            var chart = new TrendChart { Series = s, Width = 380, Height = 190, Margin = new Thickness(6) };
            chart.PointChosen += point => GoTo(point.Item);
            Trends.Children.Add(chart);
        }
        if (c.Series.Count == 0)
            Trends.Children.Add(new TextBlock { Text = "No numeric results with dates for this patient.", Foreground = Look.Dim, Margin = new Thickness(10) });
    }

    // ───────────────────────────── references ─────────────────────────────

    private Control BuildReferencesPage()
    {
        Graph.Chosen += GoToKeepingTab;
        BrokenList.ItemTemplate = new FuncDataTemplate<LinkRow>((r, _) => r == null ? new TextBlock() : new TextBlock { Text = r.Text, FontFamily = Look.Mono, FontSize = 12, Foreground = Look.Warning });
        BrokenList.DoubleTapped += (_, _) => { if (BrokenList.SelectedItem is LinkRow r) GoTo(r.Link.From, Within(r.Link.Path)); };
        var title = new TextBlock { Text = "REFERENCES THAT LEAD NOWHERE AMONG THE OPEN FILES", Foreground = Look.Heading, FontSize = 11, Margin = new Thickness(10, 6, 10, 2) };
        var bottom = new DockPanel();
        DockPanel.SetDock(title, Dock.Top);
        bottom.Children.Add(title);
        bottom.Children.Add(BrokenList);
        var page = new Grid { RowDefinitions = new RowDefinitions("*,4,150") };
        page.Children.Add(new ScrollViewer { Content = Graph, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Background = Look.Sheet });
        var split = new GridSplitter { Background = Look.Border, ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(split, 1);
        page.Children.Add(split);
        Grid.SetRow(bottom, 2);
        page.Children.Add(bottom);
        return page;
    }

    /// <summary>Goes to a resource but stays on the References tab, so the graph can be walked.</summary>
    private void GoToKeepingTab(Located target)
    {
        if (_file != null) _back.Push((_file, _resource, _path));
        ShowResource(target.File, target.Resource.Number, null);
        Say($"{target.Resource.Label} in {target.File.Name}. Double-click its box to open it on the Resource tab.");
    }

    private void FillGraph()
    {
        if (_file == null || Current is not { } r)
        {
            Graph.Show(null, [], []);
            return;
        }
        var item = new Located(_file, r);
        Graph.Show(item, References.From(Library, item), References.To(Library, item));
        Graph.Opened = GoTo;
        BrokenList.ItemsSource = References.Dangling(Library).Take(2000).Select(l => new LinkRow(l, $"{l.From.File.Name,-26} {l.From.Resource.Number,4}. {l.From.Resource.Reference,-34} {l.Path,-28} → {l.Reference}")).ToList();
    }

    /// <summary>A path as the tree names it within a resource: "Patient.name[0]" → "name[0]".</summary>
    private static string? Within(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var dot = path.IndexOf('.');
        return dot > 0 && char.IsUpper(path[0]) ? path[(dot + 1)..] : path;
    }

    // ───────────────────────────── FHIRPath ─────────────────────────────

    private Control BuildFhirPathPage()
    {
        var go = new Button { Content = "Evaluate" };
        go.Click += (_, _) => RunFhirPath();
        FhirPathBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) RunFhirPath(); };
        FhirPathResults.ItemTemplate = new FuncDataTemplate<EvaluatedRow>((r, _) => r == null ? new TextBlock() : new TextBlock { Text = r.Text, FontFamily = Look.Mono, FontSize = 12, Foreground = Look.Text, TextWrapping = TextWrapping.Wrap });
        FhirPathResults.DoubleTapped += (_, _) => { if (FhirPathResults.SelectedItem is EvaluatedRow r) GoTo(r.Item, r.Path); };
        var bar = Bar(FhirPathBox, FhirPathScope, go);
        var hint = new TextBlock
        {
            Text = "FHIRPath, as FHIR's own search parameters and invariants are written: where(), select(), exists(), ofType(), resolve() (follows references among the open files), iif(), today(), %resource. Double-click a result to see it in the resource.",
            Foreground = Look.Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 4),
        };
        var top = new StackPanel { Children = { bar, hint, new Border { Child = FhirPathCount, Margin = new Thickness(10, 0, 10, 6) } } };
        var page = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        page.Children.Add(top);
        page.Children.Add(FhirPathResults);
        return page;
    }

    /// <summary>A box that takes the width there is, with its buttons on the right.</summary>
    private static DockPanel Bar(TextBox box, params Control[] right)
    {
        var bar = new DockPanel { Margin = new Thickness(10, 10, 10, 4) };
        foreach (var c in right.Reverse())
        {
            c.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(c, Dock.Right);
            bar.Children.Add(c);
        }
        box.MinWidth = 200;
        bar.Children.Add(box);
        return bar;
    }

    private List<(Located Item, Node Node)> _evaluated = [];

    public void RunFhirPath()
    {
        var text = FhirPathBox.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        try
        {
            var expr = FhirPathEngine.Compile(text);
            var engine = new FhirPathEngine(Library);
            IEnumerable<Located> targets = FhirPathScope.SelectedIndex switch
            {
                0 => _file != null && Current is { } r ? [new Located(_file, r)] : [],
                1 => _file != null ? _file.Resources.Select(x => new Located(_file, x)) : [],
                _ => Library.All,
            };
            var rows = new List<EvaluatedRow>();
            _evaluated = [];
            var resources = 0;
            foreach (var t in targets)
            {
                var items = engine.Evaluate(Node.Of(t.Resource), expr);
                if (items.Count > 0) resources++;
                foreach (var n in items)
                {
                    _evaluated.Add((t, n));
                    if (rows.Count < 5000)
                        rows.Add(new EvaluatedRow(t, Within(n.Path), $"{t.Resource.Reference,-34} {(n.Path.Length > 0 ? n.Path : "(computed)"),-40} {n.Type,-16} {Show(n)}"));
                }
            }
            FhirPathResults.ItemsSource = rows;
            FhirPathCount.Text = _evaluated.Count == 0 ? "Empty: nothing matches (an empty collection)." : $"{_evaluated.Count} item{(_evaluated.Count == 1 ? "" : "s")} from {resources} resource{(resources == 1 ? "" : "s")}.";
            FhirPathCount.Foreground = Look.Heading;
        }
        catch (FhirPathException e)
        {
            FhirPathResults.ItemsSource = null;
            FhirPathCount.Text = e.Message;
            FhirPathCount.Foreground = Look.Error;
        }
    }

    private static string Show(Node n)
    {
        if (n.Value != null) return n.Text;
        var s = n.Json?.ToJsonString() ?? "";
        return s.Length > 140 ? s[..140] + "…" : s;
    }

    // ───────────────────────────── search ─────────────────────────────

    private Control BuildSearchPage()
    {
        var go = new Button { Content = "Search" };
        go.Click += (_, _) => RunSearch();
        SearchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) RunSearch(); };
        SearchBox.TextChanged += (_, _) => FillSearchHelp();
        SearchResults.DoubleTapped += (_, _) => { if (SearchResults.SelectedItem is HitRow r) GoTo(r.Hit.Item, Within(r.Hit.Path)); };
        SearchResults.ItemTemplate = new FuncDataTemplate<HitRow>((r, _) => r == null ? new TextBlock() : new TextBlock { Text = r.Text, FontFamily = Look.Mono, FontSize = 12, Foreground = r.Hit.Included ? Look.Dim : Look.Text });
        var bar = Bar(SearchBox, go);
        FillSearchHelp();
        var top = new StackPanel { Children = { bar, SearchHelp, new Border { Child = SearchCount, Margin = new Thickness(10, 0, 10, 6) } } };
        var page = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        page.Children.Add(top);
        page.Children.Add(SearchResults);
        return page;
    }

    /// <summary>Under the search box: the typed resource type's search parameters, or how to write a search.</summary>
    private void FillSearchHelp()
    {
        var text = SearchBox.Text ?? "";
        var type = text.Split('?', '&')[0].Trim();
        if (type.Length > 0 && R4.IsResource(type))
        {
            var ps = R4.SearchParams(type).Where(p => !p.Name.StartsWith('_')).Select(p => $"{p.Name} ({p.Type})");
            SearchHelp.Text = $"{type}'s search parameters: {string.Join(", ", ps)}. Also _id, _lastUpdated, _include, _revinclude, _sort, _count.";
        }
        else
            SearchHelp.Text = "Type?param=value&… with R4's search parameters, as a server takes them: prefixes (ge, lt, ne, ap…), modifiers (:exact, :contains, :missing, :not, :text), chains (subject.name=…), _include and _revinclude, _sort and _count. Or plain words, found anywhere.";
    }

    public void RunSearch()
    {
        var text = SearchBox.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        try
        {
            var q = FhirQuery.Parse(text);
            var result = Search.Run(Library, q, 5000);
            _hits = [.. result.Hits];
            SearchResults.ItemsSource = result.Hits.Select(h => new HitRow(h, $"{h.Item.File.Name,-26} {h.Item.Resource.Number,4}. {h.Item.Resource.Reference,-34} {(h.Included ? "(included) " : "")}{h.Path,-30} {h.Value}")).ToList();
            SearchCount.Text = $"{result.Matches}{(result.More ? "+" : "")} found{(result.Hits.Count > result.Matches ? $", {result.Hits.Count - result.Matches} included" : "")}.{(result.Notes.Count > 0 ? "  " + string.Join("  ", result.Notes) : "")}";
            SearchCount.Foreground = Look.Heading;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or FhirPathException)
        {
            SearchCount.Text = e.Message;
            SearchCount.Foreground = Look.Error;
        }
    }

    // ───────────────────────────── problems ─────────────────────────────

    private Control BuildProblemsPage()
    {
        ProblemScope.SelectionChanged += (_, _) => FillProblems();
        ProblemList.DoubleTapped += (_, _) => { if (ProblemList.SelectedItem is ProblemRow r && r.Problem.Resource > 0) GoTo(new Located(r.File, r.File.Resource(r.Problem.Resource)), Within(r.Problem.Location)); };
        ProblemList.ItemTemplate = new FuncDataTemplate<ProblemRow>((r, _) => r == null ? new TextBlock() : new TextBlock
        {
            Text = r.Text, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = r.Problem.Severity switch { Severity.Error => Look.Error, Severity.Warning => Look.Warning, _ => Look.Dim },
        });
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(10),
            Children = { new TextBlock { Text = "Validate", VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Heading }, ProblemScope, ProblemCount },
        };
        var hint = new TextBlock
        {
            Text = "Against the FHIR R4 definitions: structure and cardinality, value formats, required value sets, reference targets, Bundle rules, and the specification's invariants. Double-click a problem to see where it is.",
            Foreground = Look.Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6),
        };
        var top = new StackPanel { Children = { bar, hint } };
        var page = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        page.Children.Add(top);
        page.Children.Add(ProblemList);
        return page;
    }

    /// <summary>The problems on show, with their files.</summary>
    public List<(FhirFile File, Problem Problem)> Problems { get; private set; } = [];

    private void FillProblems()
    {
        var files = ProblemScope.SelectedIndex == 0 ? (_file != null ? [_file] : []) : _open.ToList();
        var lib = Library;
        Problems = files.SelectMany(f => Validator.Check(f, lib).Select(p => (f, p))).ToList();
        ProblemList.ItemsSource = Problems.Select(x => new ProblemRow(x.File, x.Problem,
            $"{x.Problem.SeverityName.ToUpperInvariant(),-11} {(files.Count > 1 ? x.File.Name + "  " : "")}{(x.Problem.Resource > 0 ? $"#{x.Problem.Resource} " : "")}{x.Problem.Location}: {x.Problem.Text}{(x.Problem.Code.Length > 0 ? $"  [{x.Problem.Code}]" : "")}")).ToList();
        var errors = Problems.Count(x => x.Problem.Severity == Severity.Error);
        var warnings = Problems.Count(x => x.Problem.Severity == Severity.Warning);
        ProblemCount.Text = files.Count == 0 ? "" : Problems.Count == 0 ? "No problems: valid against R4." : $"{errors} error{(errors == 1 ? "" : "s")}, {warnings} warning{(warnings == 1 ? "" : "s")}";
        ProblemCount.Foreground = errors > 0 ? Look.Error : warnings > 0 ? Look.Warning : Look.Good;
    }

    // ───────────────────────────── the server ─────────────────────────────

    /// <summary>The FHIR server connected to (agents may read it too), or null.</summary>
    public FhirClient? Server { get; private set; }

    private FhirFile? _lastPage;

    private Control BuildServerPage()
    {
        var connect = new Button { Content = "Connect" };
        connect.Click += async (_, _) => await ConnectServer();
        ServerAuthKind.SelectionChanged += (_, _) =>
        {
            ServerToken.IsVisible = ServerAuthKind.SelectedIndex > 0;
            ServerPassword.IsVisible = ServerAuthKind.SelectedIndex == 2;
            ServerToken.Watermark = ServerAuthKind.SelectedIndex == 2 ? "user" : "token";
        };
        ServerToken.IsVisible = false;
        var get = new Button { Content = "Get" };
        get.Click += async (_, _) => await ServerGet(ServerRequest.Text ?? "");
        ServerRequest.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await ServerGet(ServerRequest.Text ?? ""); };
        NextPageButton.Click += async (_, _) => await ServerNext();
        var everything = new Button { Content = "Patient $everything" };
        everything.Click += async (_, _) =>
        {
            if (Current is { Type: "Patient", Id: { } id }) await ServerGet($"Patient/{id}/$everything");
            else Say("Select a Patient (from the server) first: $everything gathers everything about them.");
        };
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "Server", Width = 60, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Heading }, ServerUrl, ServerAuthKind, ServerToken, ServerPassword, connect } };
        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "Request", Width = 60, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Heading }, ServerRequest, get, NextPageButton, everything } };
        var hint = new TextBlock
        {
            Text = "Read-only: only GET requests are sent, so the server is never changed. What comes back opens on the left as a server result (purple), searchable, chartable and checkable like a file; File › Save As keeps it.",
            Foreground = Look.Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
        };
        var top = new StackPanel { Spacing = 8, Margin = new Thickness(10), Children = { row1, row2, hint } };
        var page = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        page.Children.Add(top);
        page.Children.Add(new ScrollViewer { Content = ServerInfoText, Background = Look.Sheet });
        return page;
    }

    /// <summary>Connects to the server in the box: reads its CapabilityStatement and shows what it serves.</summary>
    public async Task<bool> ConnectServer(HttpMessageHandler? handler = null)
    {
        var url = ServerUrl.Text?.Trim() ?? "";
        if (url.Length == 0) { Say("Type the server's base address (https://…/fhir)."); return false; }
        var auth = ServerAuthKind.SelectedIndex switch
        {
            1 => new ServerAuth("bearer", ServerToken.Text),
            2 => new ServerAuth("basic", null, ServerToken.Text, ServerPassword.Text),
            _ => ServerAuth.None,
        };
        FhirClient client;
        try
        {
            client = new FhirClient(url, auth, handler);
        }
        catch (Exception e) when (e is ArgumentException or UriFormatException)
        {
            Say(e.Message);
            return false;
        }
        Say($"Connecting to {client.Base}…");
        try
        {
            var info = FhirClient.Describe(await client.CapabilitiesAsync());
            Server?.Dispose();
            Server = client;
            ServerInfoText.Text = $"{client.Base}\n{info.Summary}\n\n" + string.Join("\n", info.Resources.Select(r => $"{r.Type,-28} {string.Join(", ", r.Interactions)}{(r.SearchParams.Count > 0 ? $"\n{"",-28} search: {string.Join(", ", r.SearchParams.Take(30))}{(r.SearchParams.Count > 30 ? "…" : "")}" : "")}"));
            Say($"Connected to {client.Base}: {info.Summary}. Agents may read it too (GET only).");
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or FhirServerException or TaskCanceledException or FormatException or System.Text.Json.JsonException or InvalidOperationException)
        {
            client.Dispose();
            Say($"Couldn't connect to {url}: {(e is TaskCanceledException ? "it didn't answer in time" : e.Message)}");
            return false;
        }
    }

    /// <summary>Sends a GET to the connected server and opens what comes back.</summary>
    public async Task<bool> ServerGet(string request)
    {
        if (Server == null) { Say("Connect to a server first."); return false; }
        request = request.Trim();
        if (request.Length == 0) return false;
        try
        {
            Say($"Getting {request}…");
            var page = await Server.GetAsync(request);
            Show(page);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or FhirServerException or TaskCanceledException or FormatException or ArgumentException or System.Text.Json.JsonException or InvalidOperationException)
        {
            Say($"The server said no to {request}: {(e is TaskCanceledException ? "it didn't answer in time" : e.Message)}");
            return false;
        }
    }

    private async Task ServerNext()
    {
        if (Server == null || _lastPage == null) return;
        try
        {
            if (await Server.NextAsync(_lastPage) is { } next) Show(next);
        }
        catch (Exception e) when (e is HttpRequestException or FhirServerException or TaskCanceledException or FormatException or ArgumentException)
        {
            Say($"Couldn't get the next page: {e.Message}");
        }
    }

    private void Show(FhirFile page)
    {
        _lastPage = page;
        NextPageButton.IsEnabled = page.Document.Link("next") != null;
        Add(page);
        Say($"{page.Name}: {page.Summary}{(page.Document.Total is { } t ? $", {t} in all" : "")}{(NextPageButton.IsEnabled ? "; Next Page for more" : "")}.");
    }
}
