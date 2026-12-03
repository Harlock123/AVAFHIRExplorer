using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Core.Server;
using AVAFHIRExplorer.Mcp;

namespace AVAFHIRExplorer;

/// <summary>An item in the sources list: a file's (or server result's) heading, or one of its resources.</summary>
public sealed record ListItem(FhirFile File, int Resource, string Text)
{
    public bool IsFile => Resource == 0;

    public override string ToString() => Text;
}

/// <summary>
/// The window: the open files and server results on the left with their resources; a resource's tree (each element
/// with its R4 definition, references followed among the open files) beside its JSON with the selected element
/// highlighted; tabs for a patient's chart with trend graphs, the reference graph, FHIRPath, search, validation
/// problems and the FHIR server; the AI Chat (F12) on the right. Built in code; its controls are reachable from tests.
/// The window always shows real values: de-identification is for what agents read (MainWindow.Agents.cs) and for the
/// copies De-identify… writes.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly List<FhirFile> _open = [];
    private FhirFile? _file;
    private int _resource;
    private string? _path;
    private double _fontSize = Look.FontSize;
    private bool _filling;
    private readonly Dictionary<TreeNode, TreeViewItem> _items = [];

    /// <summary>One key for the window's life, so copies De-identify… writes use the same stand-ins.</summary>
    private readonly Deidentifier _deidentifier = new();

    public ListBox SourceList { get; } = new() { Background = Look.Bar };
    public TreeView Tree { get; } = new() { Background = Look.Sheet };
    public SelectableTextBlock Raw { get; } = new() { FontFamily = Look.Mono, FontSize = Look.FontSize, TextWrapping = TextWrapping.NoWrap, Foreground = Look.Text, Margin = new Thickness(10) };
    public SelectableTextBlock Details { get; } = new() { TextWrapping = TextWrapping.Wrap, Foreground = Look.Text, FontSize = 12, Margin = new Thickness(10, 6) };
    public TabControl Tabs { get; } = new();
    public TextBlock txtStatusBar { get; } = new() { Foreground = Look.Heading, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    public Border ChatHolder { get; } = new() { Width = 440, IsVisible = false, BorderBrush = Look.Border, BorderThickness = new Thickness(1, 0, 0, 0) };
    /// <summary>Where pictures of the view for agents are drawn: no size, clipped, so nothing shows.</summary>
    public Panel AgentStage { get; } = new() { Width = 0, Height = 0, ClipToBounds = true, IsHitTestVisible = false };
    public MenuItem ChatMenuItem { get; } = new() { Header = "AI _Chat", InputGesture = new KeyGesture(Key.F12), ToggleType = MenuItemToggleType.CheckBox };
    public MenuItem SeeRealMenuItem { get; } = new() { Header = "Let AI Agents _See Real Values", ToggleType = MenuItemToggleType.CheckBox };
    public MenuItem AllowAgentsMenuItem { get; } = new() { Header = "_Allow AI Agents (MCP)", ToggleType = MenuItemToggleType.CheckBox };

    /// <summary>Asks for files to open (tests replace it).</summary>
    public Func<Task<IReadOnlyList<string>>> PickFiles { get; set; }

    /// <summary>Asks where to save (title, suggested name); null when cancelled (tests replace it).</summary>
    public Func<string, string, Task<string?>> PickSaveFile { get; set; }

    /// <summary>Asks for a folder (title); null when cancelled (tests replace it).</summary>
    public Func<string, Task<string?>> PickFolder { get; set; }

    /// <summary>--deidentify: agents never see real values, whatever the setting.</summary>
    public bool ForceDeidentify { get; init; }

    /// <summary>--real: agents see real values (unless --deidentify).</summary>
    public bool RealFromCommandLine { get; init; }

    public IReadOnlyList<FhirFile> OpenFiles => _open;
    public FhirFile? CurrentFile => _file;
    public int CurrentResource => _resource;
    public string? CurrentPath => _path;

    /// <summary>The open files and server results as one library: references resolve across them.</summary>
    public FhirLibrary Library => _library ??= new FhirLibrary(_open);
    private FhirLibrary? _library;

    public MainWindow() : this(null) { }

    public MainWindow(IEnumerable<string>? open)
    {
        Title = "AVA FHIR Explorer";
        Width = 1440;
        Height = 880;
        MinWidth = 760;
        MinHeight = 480;
        Background = Look.Window;
        PickFiles = AskForFiles;
        PickSaveFile = AskWhereToSave;
        PickFolder = AskForFolder;

        var root = new DockPanel();
        var menu = BuildMenu();
        DockPanel.SetDock(menu, Dock.Top);
        root.Children.Add(menu);
        var status = new Border { Child = txtStatusBar, Background = Look.Bar, BorderBrush = Look.Border, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 5) };
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(status);
        DockPanel.SetDock(ChatHolder, Dock.Right);
        root.Children.Add(ChatHolder);
        DockPanel.SetDock(AgentStage, Dock.Right);
        root.Children.Add(AgentStage);

        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("320,4,*") };
        var left = new DockPanel();
        var leftTitle = new TextBlock { Text = "FILES, SERVER RESULTS AND RESOURCES", Foreground = Look.Heading, FontSize = 11, Margin = new Thickness(10, 8, 10, 4) };
        DockPanel.SetDock(leftTitle, Dock.Top);
        left.Children.Add(leftTitle);
        left.Children.Add(SourceList);
        SourceList.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ListItem>((item, _) => item == null ? new TextBlock() : new TextBlock
        {
            Text = item.Text,
            FontWeight = item.IsFile ? FontWeight.Bold : FontWeight.Normal,
            Foreground = item.IsFile ? (item.File.Origin == Origin.Server ? Look.Server : Look.Accent) : Look.Text,
            FontSize = item.IsFile ? 12 : 12.5,
            Margin = new Thickness(item.IsFile ? 0 : 12, item.IsFile ? 6 : 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        SourceList.SelectionChanged += (_, _) =>
        {
            if (_filling || SourceList.SelectedItem is not ListItem item) return;
            ShowResource(item.File, item.IsFile ? 1 : item.Resource, null);
        };
        main.Children.Add(left);
        var split = new GridSplitter { Background = Look.Border, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(split, 1);
        main.Children.Add(split);
        Grid.SetColumn(Tabs, 2);
        main.Children.Add(Tabs);
        Tabs.ItemsSource = new[]
        {
            new TabItem { Header = "Resource", Content = BuildResourcePage(), FontSize = 14 },
            new TabItem { Header = "Chart", Content = BuildChartPage(), FontSize = 14 },
            new TabItem { Header = "References", Content = BuildReferencesPage(), FontSize = 14 },
            new TabItem { Header = "FHIRPath", Content = BuildFhirPathPage(), FontSize = 14 },
            new TabItem { Header = "Search", Content = BuildSearchPage(), FontSize = 14 },
            new TabItem { Header = "Problems", Content = BuildProblemsPage(), FontSize = 14 },
            new TabItem { Header = "Server", Content = BuildServerPage(), FontSize = 14 },
        };
        root.Children.Add(main);
        Content = root;

        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            foreach (var f in e.DataTransfer.TryGetFiles() ?? []) if (f.TryGetLocalPath() is { } p) Open(p);
        });
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = e.DataTransfer.TryGetFiles() is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None);
        DragDrop.SetAllowDrop(this, true);
        KeyDown += OnKey;
        Say("Open FHIR files: JSON, XML or NDJSON (File › Open, Ctrl+O, or drop them here), or connect to a server (Server tab). Try the samples folder.");
        SetUpAgents();
        foreach (var path in open ?? []) Open(path);
    }

    /// <summary>The tab pages by name, for tests and for going to one.</summary>
    public const int ResourceTab = 0, ChartTab = 1, ReferencesTab = 2, FhirPathTab = 3, SearchTab = 4, ProblemsTab = 5, ServerTab = 6;

    private Menu BuildMenu()
    {
        MenuItem Item(string header, Action click, Key? key = null, KeyModifiers mods = KeyModifiers.Control)
        {
            var m = new MenuItem { Header = header };
            if (key is { } k) m.InputGesture = new KeyGesture(k, mods);
            m.Click += (_, _) => click();
            return m;
        }
        var file = new MenuItem
        {
            Header = "_File",
            ItemsSource = new object[]
            {
                Item("_Open…", () => _ = OpenPicked(), Key.O),
                Item("_Close", CloseCurrent, Key.W),
                Item("Close _All", CloseAll),
                new Separator(),
                Item("Save As _JSON…", () => _ = ConvertCurrent("json")),
                Item("Save As _XML…", () => _ = ConvertCurrent("xml")),
                Item("Save As _NDJSON…", () => _ = ConvertCurrent("ndjson")),
                Item("Save _Resource…", () => _ = SaveResource()),
                new Separator(),
                Item("_Merge Open Files into a Bundle…", () => _ = MergeOpen()),
                Item("_Split Bundle into Files…", () => _ = SplitCurrent()),
                Item("_De-identify…", () => _ = DeidentifyCurrent()),
                new Separator(),
                Item("Export _Tree…", () => _ = ExportTree()),
                Item("Export _Chart…", () => _ = ExportChart()),
                Item("Export Search _Results…", () => _ = ExportSearch()),
                Item("Export _Problems…", () => _ = ExportProblems()),
                new Separator(),
                Item("E_xit", Close),
            },
        };
        var view = new MenuItem
        {
            Header = "_View",
            ItemsSource = new object[]
            {
                Item("_Bigger Text", () => SetFont(_fontSize + 1), Key.OemPlus),
                Item("_Smaller Text", () => SetFont(_fontSize - 1), Key.OemMinus),
                Item("_Expand the Tree", () => ExpandAll(true)),
                Item("_Collapse the Tree", () => ExpandAll(false)),
                new Separator(),
                Item("_Follow Reference", FollowSelected, Key.F, KeyModifiers.Control),
                Item("_Back", GoBack, Key.Left, KeyModifiers.Alt),
            },
        };
        ChatMenuItem.Click += OnToggleChatClick;
        SeeRealMenuItem.Click += OnSeeRealClick;
        AllowAgentsMenuItem.Click += OnAllowAgentsClick;
        var ai = new MenuItem
        {
            Header = "_AI",
            ItemsSource = new object[]
            {
                ChatMenuItem,
                new Separator(),
                SeeRealMenuItem,
                Item("_Working Folder…", () => OnWorkingFolderClick(null, new RoutedEventArgs())),
                new Separator(),
                AllowAgentsMenuItem,
                Item("C_onnect an Agent…", () => _ = ShowConnect()),
            },
        };
        var help = new MenuItem
        {
            Header = "_Help",
            ItemsSource = new object[] { Item("_About", () => Say($"AVA FHIR Explorer {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}: FHIR R4 (4.0.1) files and servers, with the specification's definitions, search parameters and invariants. MIT licence, Lonnie Watson.")) },
        };
        return new Menu { ItemsSource = new[] { file, view, ai, help }, Background = Look.Bar };
    }

    private Control BuildResourcePage()
    {
        Tree.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            if (Tree.SelectedItem is TreeViewItem { Tag: TreeNode n }) SelectNode(n);
        };
        Tree.DoubleTapped += (_, _) => FollowSelected();
        var rawScroll = new ScrollViewer { Content = Raw, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Look.Sheet };
        _rawScroll = rawScroll;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("6*,4,5*") };
        top.Children.Add(Tree);
        var split = new GridSplitter { Background = Look.Border, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(split, 1);
        top.Children.Add(split);
        Grid.SetColumn(rawScroll, 2);
        top.Children.Add(rawScroll);
        var page = new Grid { RowDefinitions = new RowDefinitions("*,4,140") };
        page.Children.Add(top);
        var hsplit = new GridSplitter { Background = Look.Border, ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(hsplit, 1);
        page.Children.Add(hsplit);
        var details = new ScrollViewer { Content = Details, Background = Look.Bar };
        Grid.SetRow(details, 2);
        page.Children.Add(details);
        return page;
    }

    private ScrollViewer? _rawScroll;

    // ───────────────────────────── opening ─────────────────────────────

    /// <summary>Opens a file (or selects it if it's open already); false, with a line in the status bar, if it can't be read.</summary>
    public bool Open(string path)
    {
        var full = Path.GetFullPath(path);
        var existing = _open.FirstOrDefault(f => f.Path == full);
        if (existing != null)
        {
            ShowResource(existing, 1, null);
            return true;
        }
        try
        {
            var file = FhirFile.Load(full);
            Add(file);
            Say($"Opened {file.Name}: {file.Summary}.");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException or System.Text.Json.JsonException)
        {
            Say($"Couldn't open {Path.GetFileName(full)}: {e.Message}");
            return false;
        }
    }

    /// <summary>Adds a file or server result to the open sources, replacing one of the same path, and shows it.</summary>
    public void Add(FhirFile file)
    {
        var at = _open.FindIndex(f => f.Path == file.Path);
        if (at >= 0) _open[at] = file;
        else _open.Add(file);
        Changed();
        ShowResource(file, 1, null);
    }

    /// <summary>After the open sources change: the list, the library, the patients, the problems.</summary>
    private void Changed()
    {
        _library = null;
        RefillList();
        RefreshPatients();
        FillProblems();
    }

    private async Task OpenPicked()
    {
        foreach (var p in await PickFiles()) Open(p);
    }

    private async Task<IReadOnlyList<string>> AskForFiles()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open FHIR files",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("FHIR (JSON, XML, NDJSON)") { Patterns = ["*.json", "*.xml", "*.ndjson", "*.jsonl", "*.fhir"] },
                new FilePickerFileType("All files") { Patterns = ["*"] },
            ],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    private async Task<string?> AskWhereToSave(string title, string suggested)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = suggested, ShowOverwritePrompt = true });
        return file?.TryGetLocalPath();
    }

    private async Task<string?> AskForFolder(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public void CloseCurrent()
    {
        if (_file == null) return;
        _open.Remove(_file);
        _file = null;
        Changed();
        if (_open.Count > 0) ShowResource(_open[0], 1, null);
        else ClearView();
    }

    public void CloseAll()
    {
        _open.Clear();
        _file = null;
        Changed();
        ClearView();
    }

    private void ClearView()
    {
        _resource = 0;
        _path = null;
        Tree.Items.Clear();
        _items.Clear();
        Raw.Inlines?.Clear();
        Details.Text = "";
        Graph.Show(null, [], []);
        Title = "AVA FHIR Explorer";
    }

    private void RefillList()
    {
        _filling = true;
        var items = new List<ListItem>();
        foreach (var f in _open)
        {
            items.Add(new ListItem(f, 0, $"{(f.Origin == Origin.Server ? "⇅ " : "")}{f.Name}  ·  {f.Summary}"));
            items.AddRange(f.Resources.Take(5000).Select(r => new ListItem(f, r.Number, $"{r.Number}. {r.Label}")));
        }
        SourceList.ItemsSource = items;
        _filling = false;
    }

    // ───────────────────────────── showing a resource ─────────────────────────────

    private readonly Stack<(FhirFile File, int Resource, string? Path)> _back = new();

    /// <summary>Shows a resource of an open file, and selects the element at <paramref name="path"/> if given.</summary>
    public void ShowResource(FhirFile file, int resource, string? path)
    {
        if (file.Resources.Count == 0)
        {
            _file = file;
            _resource = 0;
            ClearView();
            Say($"{file.Name} holds no resources.");
            return;
        }
        resource = Math.Clamp(resource, 1, file.Resources.Count);
        var changed = file != _file || resource != _resource;
        _file = file;
        _resource = resource;
        Title = $"{file.Name} - AVA FHIR Explorer";
        _filling = true;
        if (SourceList.ItemsSource is IEnumerable<ListItem> items)
            SourceList.SelectedItem = items.FirstOrDefault(i => i.File == file && i.Resource == resource);
        _filling = false;
        if (changed)
        {
            FillTree();
            FillGraph();
            if (ProblemScope.SelectedIndex == 0) FillProblems();
        }
        if (path is { Length: > 0 } && Find(path) is { } node) SelectNode(node, fromTree: false);
        else if (changed) SelectNode(null, fromTree: false);
    }

    /// <summary>The resource on show.</summary>
    public FhirResource? Current => _file != null && _resource > 0 ? _file.Resource(_resource) : null;

    private TreeNode? _root;

    private void FillTree()
    {
        Tree.Items.Clear();
        _items.Clear();
        if (_file == null || Current is not { } r) return;
        _filling = true;
        _root = FhirTree.Resource(_file.Document, r, Library);
        var item = Item(_root, 0);
        item.IsExpanded = true;
        Tree.Items.Add(item);
        _filling = false;
    }

    private TreeViewItem Item(TreeNode n, int depth)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        header.Children.Add(new TextBlock { Text = n.Label, FontWeight = depth == 0 ? FontWeight.Bold : FontWeight.Normal, Foreground = depth == 0 ? Look.Accent : Look.Text, FontSize = _fontSize - 1 });
        if (n.Value is { Length: > 0 } v && depth > 0)
            header.Children.Add(new TextBlock { Text = "= " + (v.Length > 60 ? v[..60] + "…" : v), Foreground = n.Target != null ? Look.Link : Look.Value, FontFamily = Look.Mono, FontSize = _fontSize - 1, TextDecorations = n.Target != null ? TextDecorations.Underline : null });
        if (n.Target != null)
            header.Children.Add(new TextBlock { Text = "→ " + n.Target.Resource.Label, Foreground = Look.Link, FontSize = _fontSize - 2.5, VerticalAlignment = VerticalAlignment.Center });
        else if (n.Brief is { Length: > 0 } d)
            header.Children.Add(new TextBlock { Text = d.Length > 80 ? d[..80] + "…" : d, Foreground = Look.Dim, FontSize = _fontSize - 2.5, VerticalAlignment = VerticalAlignment.Center });
        var item = new TreeViewItem { Header = header, Tag = n, IsExpanded = depth == 0 };
        _items[n] = item;
        foreach (var c in n.Children) item.Items.Add(Item(c, depth + 1));
        return item;
    }

    private TreeNode? Find(string path)
    {
        if (_root == null) return null;
        var all = _root.Flatten().ToList();
        return all.FirstOrDefault(n => n.Path == path) ?? all.FirstOrDefault(n => n.Path.EndsWith(":" + path, StringComparison.Ordinal));
    }

    /// <summary>Selects a node: highlighted in the JSON, its definition below, and selected in the tree.</summary>
    private void SelectNode(TreeNode? n, bool fromTree = true)
    {
        _path = n?.Path;
        if (_file == null) return;
        // The resource's own JSON (not the whole Bundle's), with the element highlighted and scrolled into view.
        var (text, offset) = RawOf(_root);
        var highlight = n ?? _root;
        var start = highlight is { Start: >= 0 } h ? h.Start - offset : -1;
        RawText.Fill(Raw.Inlines!, text, n != null ? start : -1, n?.Length ?? 0, json: true);
        ScrollRawTo(text, Math.Max(0, start));
        if (n != null && !fromTree && _items.TryGetValue(n, out var item))
        {
            _filling = true;
            for (var parent = item.Parent as TreeViewItem; parent != null; parent = parent.Parent as TreeViewItem) parent.IsExpanded = true;
            Tree.SelectedItem = item;
            item.BringIntoView();
            _filling = false;
        }
        Details.Text = n == null || n == _root ? ResourceDetails() : NodeDetails(n);
    }

    private string NodeDetails(TreeNode n)
    {
        var where = n.Path.Contains(':', StringComparison.Ordinal) ? n.Path[(n.Path.IndexOf(':') + 1)..] : n.Path;
        var text = $"{where}{(n.Value is { } v ? $"  =  {v}" : "")}\n{n.Definition ?? "No definition: this element isn't in FHIR R4."}";
        if (n.Target is { } t) text += $"\n→ {t.Resource.Label} in {t.File.Name}. Double-click (or Ctrl+F) to follow it; Alt+← comes back.";
        return text;
    }

    private string ResourceDetails()
    {
        if (Current is not { } r) return "";
        var lines = new List<string> { $"{r.Label}{(r.FullUrl is { } u ? $"   ({u})" : "")}" };
        if (FhirDescriptions.Resource(r.Type) is { } d) lines.Add(d);
        var lib = Library;
        var item = new Located(_file!, r);
        var outgoing = References.From(lib, item);
        var incoming = References.To(lib, item);
        lines.Add($"Refers to {outgoing.Count} ({outgoing.Count(l => l.Resolved)} found among the open files); referred to by {incoming.Count}.");
        return string.Join("\n", lines);
    }

    /// <summary>A resource's span of the file's JSON, its lines whole, and where it starts.</summary>
    private (string Text, int Offset) RawOf(TreeNode? root)
    {
        var text = _file!.Document.Text;
        if (root is not { Start: >= 0, Length: > 0 }) return (text, 0);
        var start = text.LastIndexOf('\n', Math.Max(0, root.Start - 1)) + 1;
        var end = Math.Min(text.Length, root.Start + root.Length);
        return (text[start..end], start);
    }

    /// <summary>Scrolls the JSON so a character offset is in view, once it's laid out.</summary>
    private void ScrollRawTo(string text, int offset)
    {
        if (_rawScroll == null) return;
        var line = offset <= 0 ? 0 : text.AsSpan(0, Math.Min(offset, text.Length)).Count('\n');
        var lines = Math.Max(1, text.AsSpan().Count('\n') + 1);
        void Scroll()
        {
            var height = Raw.Bounds.Height > 0 ? (Raw.Bounds.Height - Raw.Margin.Top - Raw.Margin.Bottom) / lines : _fontSize * 1.32;
            _rawScroll.Offset = new Vector(0, Math.Max(0, line * height - _rawScroll.Viewport.Height / 3));
        }
        Scroll();
        Avalonia.Threading.Dispatcher.UIThread.Post(Scroll, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Follows the selected reference to the resource it points at (Back returns).</summary>
    public void FollowSelected()
    {
        var node = _path != null ? Find(_path) : null;
        if (node is { Target: null } && _path!.EndsWith(".reference", StringComparison.Ordinal)) node = Find(_path[..^".reference".Length]);
        if (node is not { Target: { } t }) { Say("Select a reference that leads to an open resource (shown in blue) to follow it."); return; }
        GoTo(t);
    }

    /// <summary>Goes to a resource on the Resource tab, remembering where it came from.</summary>
    public void GoTo(Located target, string? path = null)
    {
        if (_file != null) _back.Push((_file, _resource, _path));
        Tabs.SelectedIndex = ResourceTab;
        ShowResource(target.File, target.Resource.Number, path);
        Say($"{target.Resource.Label} in {target.File.Name}.");
    }

    public void GoBack()
    {
        while (_back.Count > 0)
        {
            var (f, r, p) = _back.Pop();
            if (!_open.Contains(f)) continue;
            Tabs.SelectedIndex = ResourceTab;
            ShowResource(f, r, p);
            return;
        }
        Say("Nothing to go back to.");
    }

    /// <summary>Goes to a file (open), resource and element, on the Resource tab.</summary>
    public void GoTo(string file, int resource, string? path)
    {
        var f = _open.FirstOrDefault(x => x.Path == file || x.Name == file);
        if (f == null) return;
        if (_file != null) _back.Push((_file, _resource, _path));
        Tabs.SelectedIndex = ResourceTab;
        ShowResource(f, resource, path);
    }

    private void ExpandAll(bool open)
    {
        foreach (var item in _items.Values) item.IsExpanded = open;
        if (!open && _root != null && _items.TryGetValue(_root, out var top)) top.IsExpanded = true;
    }

    private void SetFont(double size)
    {
        _fontSize = Math.Clamp(size, Look.SmallestFont, Look.BiggestFont);
        Raw.FontSize = _fontSize;
        if (_file != null)
        {
            var path = _path;
            FillTree();
            if (path != null && Find(path) is { } n) SelectNode(n, fromTree: false);
            else SelectNode(null, fromTree: false);
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F12)
        {
            ToggleChat();
            e.Handled = true;
        }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O)
        {
            _ = OpenPicked();
            e.Handled = true;
        }
    }

    // ───────────────────────────── what agents see of the window ─────────────────────────────

    /// <summary>What the window shows, for agents (get_view, checkpoints).</summary>
    internal ViewState CurrentView => new(_open.Select(f => f.Path).ToList(), _file?.Path, _file != null ? _resource : 0,
        _path is { } p && p.IndexOf(':') is var colon and >= 0 ? p[(colon + 1)..] : _path);

    /// <summary>Shows what an agent asked for (show_in_view, restore_checkpoint): opens files, selects the resource and element.</summary>
    internal void ShowView(ViewState view)
    {
        foreach (var f in view.Files)
            if (_open.All(o => o.Path != f) && File.Exists(f)) Open(f);
        if (view.File is { } file && _open.FirstOrDefault(o => o.Path == file) is { } open)
        {
            Tabs.SelectedIndex = ResourceTab;
            ShowResource(open, Math.Max(1, view.Resource), view.Path);
        }
    }

    /// <summary>A line in the status bar.</summary>
    internal void Say(string text) => txtStatusBar.Text = text;
}
