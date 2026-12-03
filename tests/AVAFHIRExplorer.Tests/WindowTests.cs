using System.IO.Pipelines;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using AVAFHIRExplorer.Agents;
using AVAFHIRExplorer.Agents.Chat;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Core.Fhir;
using AVAFHIRExplorer.Mcp;
using AVAFHIRExplorer.Tests.Agents;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static AVAFHIRExplorer.Tests.Agents.FakeModelServer;

namespace AVAFHIRExplorer.Tests;

/// <summary>The window, driven headless: opening files, the tree and JSON, the chart, references, FHIRPath, search, problems, the server and the commands.</summary>
public sealed class WindowTests
{
    private static void Settle(int times = 20)
    {
        for (var i = 0; i < times; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
    }

    internal static MainWindow Open(string root, params string[] files)
    {
        var window = new MainWindow(files.Select(f => Path.Combine(root, f)));
        window.Show();
        Settle();
        return window;
    }

    private static string Highlighted(MainWindow w) =>
        string.Concat(w.Raw.Inlines!.OfType<Run>().Where(r => r.Background != null).Select(r => r.Text));

    [Fact]
    public void A_file_opens_into_its_resources_the_tree_and_the_json() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy();
        var w = Open(root, "patient-everything.json", "admission-bundle.json");
        try
        {
            Assert.Equal(2, w.OpenFiles.Count);
            var items = ((IEnumerable<ListItem>)w.SourceList.ItemsSource!).ToList();
            Assert.Equal(2 + 55 + 16, items.Count);

            var a1c = w.OpenFiles[0].Document.Find("Observation/obs-a1c-007").Number;
            w.ShowResource(w.OpenFiles[0], a1c, "valueQuantity.value");
            Settle();
            Assert.Equal(a1c, w.CurrentResource);
            Assert.Equal("6.8", Highlighted(w));
            Assert.Contains("Quantity.value", w.Details.Text);
            var selected = Assert.IsType<TreeViewItem>(w.Tree.SelectedItem);
            Assert.EndsWith(":valueQuantity.value", ((TreeNode)selected.Tag!).Path);

            // Following a reference, and coming back.
            w.ShowResource(w.OpenFiles[0], a1c, "subject.reference");
            Assert.Equal("subject.reference", w.CurrentView.Path);
            w.FollowSelected();
            Settle();
            Assert.Equal("Patient/pat-771030", w.Current!.Reference);
            w.GoBack();
            Assert.Equal(a1c, w.CurrentResource);

            w.GoTo(w.OpenFiles[1].Path, 1, "birthDate");
            Settle();
            Assert.Equal("\"1958-09-14\"", Highlighted(w));
            Assert.Contains("date of birth", w.Details.Text, StringComparison.OrdinalIgnoreCase);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void The_chart_references_fhirpath_search_and_problems_fill_their_tabs() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy();
        var w = Open(root, "patient-everything.json", "observations.ndjson", "invalid-bundle.json");
        try
        {
            Assert.True(w.ChoosePatient("MRN771030"));
            Settle();
            Assert.Contains("Thaddeus O. Brightwater", w.Demographics.Text);
            Assert.True(w.Trends.Children.OfType<TrendChart>().Count() >= 4);
            Assert.Contains(w.Trends.Children.OfType<TrendChart>(), t => t.Series!.Code == "4548-4" && t.Series.Points.Count == 7);
            Assert.Contains(((IEnumerable<MainWindow.ChartRowItem>)w.ChartList.ItemsSource!), r => r.Text.Contains("Diabetes mellitus type 2", StringComparison.Ordinal));

            var everything = w.OpenFiles[0];
            w.ShowResource(everything, everything.Document.Find("Observation/obs-a1c-007").Number, null);
            Assert.Equal(2, w.Graph.Outgoing.Count);
            Assert.Equal("DiagnosticReport/dr-2026-11", Assert.Single(w.Graph.Incoming).From.Resource.Reference);
            Assert.Contains(((IEnumerable<MainWindow.LinkRow>)w.BrokenList.ItemsSource!), r => r.Link.Reference == "Patient/pat-missing");

            w.FhirPathBox.Text = "Observation.where(code.coding.code = '4548-4').value.value";
            w.FhirPathScope.SelectedIndex = 1;
            w.RunFhirPath();
            Assert.Equal(7, ((IEnumerable<MainWindow.EvaluatedRow>)w.FhirPathResults.ItemsSource!).Count());
            w.FhirPathBox.Text = "name.where(";
            w.RunFhirPath();
            Assert.Same(Look.Error, w.FhirPathCount.Foreground);

            w.SearchBox.Text = "Observation?code=http://loinc.org|4548-4&_sort=-date";
            Settle();
            Assert.Contains("value-quantity", w.SearchHelp.Text);
            w.RunSearch();
            var hits = ((IEnumerable<MainWindow.HitRow>)w.SearchResults.ItemsSource!).ToList();
            Assert.Equal(7, hits.Count);
            Assert.StartsWith("7 found", w.SearchCount.Text);
            Assert.Equal("obs-a1c-007", hits[0].Hit.Item.Resource.Id);

            w.ShowResource(w.OpenFiles[2], 1, null);
            w.ProblemScope.SelectedIndex = 0;
            Assert.Equal(13, w.Problems.Count(p => p.Problem.Severity == Core.Severity.Error));
            Assert.StartsWith("13 errors", w.ProblemCount.Text);
            w.ProblemScope.SelectedIndex = 1;
            Assert.All(w.Problems.Where(p => p.Problem.Severity == Core.Severity.Error), p => Assert.Equal("invalid-bundle.json", p.File.Name));
            // The NDJSON's other patient isn't open: a warning for each of their observations.
            Assert.Equal(12, w.Problems.Count(p => p.File.Name == "observations.ndjson" && p.Problem.Text.Contains("pat-204517", StringComparison.Ordinal)));
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Save_as_merge_split_de_identify_and_export_write_copies_and_never_over_the_original() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy();
        var w = Open(root, "patient-everything.json", "patient.xml");
        var answers = new Queue<string?>();
        w.PickSaveFile = (_, _) => Task.FromResult(answers.Dequeue());
        try
        {
            var original = File.ReadAllText(Path.Combine(root, "patient-everything.json"));
            w.ShowResource(w.OpenFiles[0], 1, null);
            answers.Enqueue(Path.Combine(root, "everything.xml"));
            AgentTests.Wait(w.ConvertCurrent("xml").ContinueWith(_ => true));
            Assert.Equal(FhirFormat.Xml, w.CurrentFile!.Format);
            Assert.Equal(55, w.CurrentFile.Resources.Count);

            w.ShowResource(w.OpenFiles[0], 1, null);
            answers.Enqueue(Path.Combine(root, "everything.ndjson"));
            AgentTests.Wait(w.ConvertCurrent("ndjson").ContinueWith(_ => true));
            Assert.Equal(55, File.ReadAllLines(Path.Combine(root, "everything.ndjson")).Length);

            w.ShowResource(w.OpenFiles[0], 1, null);
            answers.Enqueue(Path.Combine(root, "patient-everything.json"));
            AgentTests.Wait(w.DeidentifyCurrent().ContinueWith(_ => true));
            Assert.Contains("never written over", w.txtStatusBar.Text);
            answers.Enqueue(Path.Combine(root, "deid.json"));
            AgentTests.Wait(w.DeidentifyCurrent().ContinueWith(_ => true));
            Assert.DoesNotContain("Brightwater", File.ReadAllText(Path.Combine(root, "deid.json")));
            Assert.Equal(original, File.ReadAllText(Path.Combine(root, "patient-everything.json")));

            answers.Enqueue(Path.Combine(root, "merged.json"));
            var before = w.OpenFiles.Sum(f => f.Resources.Count);
            AgentTests.Wait(w.MergeOpen().ContinueWith(_ => true));
            Assert.Equal(before, w.CurrentFile!.Resources.Count);

            var folder = Path.Combine(root, "split");
            w.PickFolder = _ => Task.FromResult<string?>(folder);
            w.ShowResource(w.OpenFiles[0], 1, null);
            AgentTests.Wait(w.SplitCurrent().ContinueWith(_ => true));
            Assert.Equal(55, Directory.GetFiles(folder).Length);
            Assert.True(File.Exists(Path.Combine(folder, "Patient-pat-771030.json")));
            AgentTests.Wait(w.SplitCurrent().ContinueWith(_ => true));
            Assert.Contains("empty folder", w.txtStatusBar.Text);

            w.SearchBox.Text = "Observation?code=4548-4";
            w.RunSearch();
            answers.Enqueue(Path.Combine(root, "a1c.xlsx"));
            AgentTests.Wait(w.ExportSearch().ContinueWith(_ => true));
            Assert.True(File.Exists(Path.Combine(root, "a1c.xlsx")));
            Assert.True(w.ChoosePatient("Brightwater"));
            answers.Enqueue(Path.Combine(root, "chart.csv"));
            AgentTests.Wait(w.ExportChart().ContinueWith(_ => true));
            Assert.Contains("Hemoglobin A1c", File.ReadAllText(Path.Combine(root, "chart.csv")));
        }
        finally { w.Close(); }
    });

    [Fact]
    public void A_file_that_isnt_fhir_is_refused_with_a_reason() => HeadlessApp.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("fhir-bad-").FullName;
        File.WriteAllText(Path.Combine(root, "notes.txt"), "just some notes");
        var w = new MainWindow();
        w.Show();
        try
        {
            Assert.False(w.Open(Path.Combine(root, "notes.txt")));
            Assert.StartsWith("Couldn't open notes.txt", w.txtStatusBar.Text);
            Assert.Empty(w.OpenFiles);
        }
        finally { w.Close(); }
    });

    [Fact]
    public void The_server_tab_connects_reads_pages_and_opens_what_comes_back() => HeadlessApp.Run(() =>
    {
        var w = new MainWindow();
        w.Show();
        try
        {
            var fake = new CoreTests.FakeServer();
            w.ServerUrl.Text = "https://fake.example/fhir";
            Assert.True(AgentTests.Wait(w.ConnectServer(fake)));
            Assert.Contains("Fake FHIR", w.ServerInfoText.Text);
            Assert.NotNull(w.Server);
            Assert.True(AgentTests.Wait(w.ServerGet("Patient?name=brightwater")));
            Assert.Equal(Origin.Server, w.CurrentFile!.Origin);
            Assert.True(w.NextPageButton.IsEnabled);
            Assert.True(AgentTests.Wait(w.ServerGet("Patient/pat-771030/$everything")));
            Assert.Equal(55, w.CurrentFile.Resources.Count);
            Assert.True(w.ChoosePatient("MRN771030"));
            Assert.False(AgentTests.Wait(w.ServerGet("Patient/nobody")));
            Assert.Contains("No such resource", w.txtStatusBar.Text);
            Assert.All(fake.Seen, s => Assert.Equal(HttpMethod.Get, s.Method));
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Agents_show_resources_in_the_window_and_see_real_values_only_when_allowed() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy();
        var w = Open(root, "admission-bundle.json");
        w.AgentSettings.WorkingFolder = "";
        var bridge = AgentTests.Wait(McpToolBridge.StartAsync(w.Agents.ChatHost(() => w.AgentRoot, () => "Claude")));
        try
        {
            JsonElement Call(string tool, object args)
            {
                var o = AgentTests.Wait(bridge.CallAsync(tool, JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));
                Assert.False(o.IsError, $"{tool}: {o.Text}");
                return JsonDocument.Parse(o.Text).RootElement.Clone();
            }
            Assert.Equal(root, w.AgentRoot);
            // Agents see stand-in ids, so they name resources by number or type.
            var a1c = Samples.Load("patient-everything.json").Document.Find("Observation/obs-a1c-007").Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("no resource", AgentTests.Wait(bridge.CallAsync("show_in_view", JsonSerializer.SerializeToElement(new { file = "patient-everything.json", resource = "Observation/obs-a1c-007" }).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()))).Text);
            Call("show_in_view", new { file = "patient-everything.json", resource = a1c, path = "valueQuantity.value" });
            Settle();
            Assert.Equal("patient-everything.json", w.CurrentFile!.Name);
            Assert.Equal("6.8", Highlighted(w));
            Assert.Contains("Claude", w.txtStatusBar.Text);

            Assert.False(w.AgentsSeeRealValues);
            Call("show_in_view", new { file = "admission-bundle.json", resource = "Patient", path = "name[0].family" });
            var view = Call("get_view", new { });
            Assert.True(view.GetProperty("deidentified").GetBoolean());
            Assert.NotEqual("Quillfeather", view.GetProperty("value").GetString());
            Assert.Equal("\"Quillfeather\"", Highlighted(w));

            Assert.StartsWith("AI agents now see real values", w.SetAgentsSeeRealValues(true));
            Assert.Equal("Quillfeather", Call("get_view", new { }).GetProperty("value").GetString());
            Assert.StartsWith("AI agents see de-identified values", w.SetAgentsSeeRealValues(false));
            Assert.NotEqual("Quillfeather", Call("get_view", new { }).GetProperty("value").GetString());
        }
        finally
        {
            AgentTests.Wait(bridge.DisposeAsync().AsTask().ContinueWith(_ => true));
            w.Close();
        }
    });

    [Fact]
    public void Started_with_deidentify_agents_never_see_real_values() => HeadlessApp.Run(() =>
    {
        var w = new MainWindow { ForceDeidentify = true };
        w.Show();
        try
        {
            Assert.Contains("--deidentify", w.SetAgentsSeeRealValues(true));
            Assert.False(w.AgentsSeeRealValues);
            Assert.False(w.SeeRealMenuItem.IsEnabled);
            var real = new MainWindow { RealFromCommandLine = true };
            real.Show();
            Assert.True(real.AgentsSeeRealValues);
            real.Close();
        }
        finally { w.Close(); }
    });

    [Fact]
    public void F12_opens_and_closes_the_ai_chat() => HeadlessApp.Run(() =>
    {
        var w = new MainWindow();
        w.ChatKeys = (new ApiKeyStore(null, null), new ApiKeyStore(null, null));
        w.AgentSettings.ChatOpen = false;
        w.Show();
        try
        {
            w.Focus();
            w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.F12 });
            Assert.True(w.ChatHolder.IsVisible);
            Assert.True(w.ChatMenuItem.IsChecked);
            Assert.NotNull(w.Chat);
            w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.F12 });
            Assert.False(w.ChatHolder.IsVisible);
        }
        finally { w.Close(); }
    });
}

/// <summary>The window's doors for outside agents: the pipe for <c>AVAFHIRExplorer --mcp --attach</c>, and the network door.</summary>
public sealed class LiveAgentTests
{
    [Fact]
    public void An_outside_agent_attaches_through_the_pipe_and_shows_a_resource_in_the_window() => HeadlessApp.Run(() =>
    {
        var root = Samples.Copy();
        var w = new MainWindow { AgentPipe = "avafhirexplorer-test-" + Guid.NewGuid().ToString("N") };
        w.Show();
        Assert.StartsWith("AI agents may connect", w.SetAllowAgents(true));
        Assert.True(LiveListener.Answers(w.AgentPipe));
        var bridge = new LiveBridge(w.AgentPipe, root);
        Pipe up = new(), down = new();
        var server = McpServer.Create(new StreamServerTransport(up.Reader.AsStream(), down.Writer.AsStream(), "attach"), bridge.Options());
        using var stop = new CancellationTokenSource();
        var serving = Task.Run(() => server.RunAsync(stop.Token));
        var client = AgentTests.Wait(McpClient.CreateAsync(new StreamClientTransport(up.Writer.AsStream(), down.Reader.AsStream())));
        try
        {
            Assert.Contains("live app", client.ServerInstructions);
            var tools = AgentTests.Wait(client.ListToolsAsync().AsTask());
            Assert.Equal(AgentTests.ToolNames.Length, tools.Count);
            var listed = AgentTests.Wait(client.CallToolAsync("list_files", new Dictionary<string, object?>()).AsTask());
            Assert.False(listed.IsError == true, string.Join(" ", listed.Content.OfType<TextContentBlock>().Select(t => t.Text)));
            Assert.Contains("patient-everything.json", string.Join(" ", listed.Content.OfType<TextContentBlock>().Select(t => t.Text)));
            var shown = AgentTests.Wait(client.CallToolAsync("show_in_view", new Dictionary<string, object?> { ["file"] = "claim-bundle.json", ["resource"] = "Claim", ["path"] = "total.value" }).AsTask());
            Assert.False(shown.IsError == true, string.Join(" ", shown.Content.OfType<TextContentBlock>().Select(t => t.Text)));
            Assert.Equal("claim-bundle.json", w.CurrentFile!.Name);
            Assert.EndsWith(":total.value", w.CurrentPath);
        }
        finally
        {
            AgentTests.Wait(client.DisposeAsync().AsTask().ContinueWith(_ => true));
            stop.Cancel();
            AgentTests.Wait(serving.ContinueWith(_ => true));
            AgentTests.Wait(bridge.DisposeAsync().AsTask().ContinueWith(_ => true));
            Assert.Equal("AI agents are shut out.", w.SetAllowAgents(false));
            AgentTests.Wait(w.Agents.StopAsync().ContinueWith(_ => true));
            w.Close();
        }
    });

    [Fact]
    public void The_network_door_opens_on_the_settings_and_wants_the_token() => HeadlessApp.Run(() =>
    {
        var w = new MainWindow();
        w.Show();
        try
        {
            Assert.Equal(8781, new AgentSettings().NetworkAgentsPort);
            Assert.Equal(8781, McpCommandLine.NetworkPort);
            Assert.Equal("AVAFHIREXPLORER_MCP_TOKEN", McpCommandLine.TokenVariable);
            w.AgentSettings.AllowNetworkAgents = true;
            w.AgentSettings.NetworkAgentsAddress = "localhost";
            w.AgentSettings.NetworkAgentsPort = 0;
            w.AgentSettings.NetworkAgentsFolder = Samples.Copy();
            Assert.StartsWith("AI agents on other computers may connect", AgentTests.Wait(w.SyncNetworkAsync()));
            using var http = new HttpClient();
            var refused = AgentTests.Wait(http.PostAsync(w.Agents.NetworkUrls.First(), new StringContent("{}", System.Text.Encoding.UTF8, "application/json")));
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, refused.StatusCode);
            w.AgentSettings.Save();
            Assert.DoesNotContain(w.NetworkToken, File.ReadAllText(AgentSettings.Path));
            Assert.StartsWith(AgentSettings.FolderOverride!, AgentSettings.Path);
        }
        finally
        {
            w.AgentSettings.AllowNetworkAgents = false;
            AgentTests.Wait(w.SyncNetworkAsync());
            w.Close();
        }
    });

    [Fact]
    public void The_pipe_name_and_command_line_have_this_programs_names() => HeadlessApp.Run(() =>
    {
        Assert.StartsWith("AVAFHIRExplorer-mcp-", LiveProtocol.PipeName);
        Assert.Contains("AVAFHIREXPLORER_MCP_TOKEN", McpCommandLine.Usage);
        Assert.Contains("--deidentify", McpCommandLine.Usage);
        Assert.Contains("--real", McpCommandLine.Usage);
        Assert.EndsWith("AVAFHIRExplorer", Path.GetDirectoryName(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AVAFHIRExplorer", "x")));
        var output = new MemoryStream();
        var log = new StringWriter();
        Assert.Equal(2, AgentTests.Wait(McpCommandLine.RunAsync(["--mcp", "--bogus"], () => throw new InvalidOperationException(), new AVAFHIRExplorer.Tests.Agents.AvaloniaThread(), new MemoryStream(), output, log)));
        Assert.Contains("Unknown option --bogus", log.ToString());
        Assert.Equal(0, output.Length);
    });
}

/// <summary>
/// The README's pictures (FHIR_SHOTS set to a folder): the resource tree beside its JSON, the chart with trends, the
/// reference graph, FHIRPath, search, problems, and the AI Chat answering on a scripted local model. Off unless
/// FHIR_SHOTS is set.
/// </summary>
public sealed class Screenshots
{
    private static void Settle(int times = 30)
    {
        for (var i = 0; i < times; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    private static void Save(Window w, string path)
    {
        Settle();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = w.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(path);
    }

    [Fact]
    public void Main_window() => HeadlessApp.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("FHIR_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var root = Samples.Copy();
        var w = new MainWindow(new[] { "patient-everything.json", "observations.ndjson", "admission-bundle.json", "invalid-bundle.json" }.Select(f => Path.Combine(root, f))) { Width = 1560, Height = 940 };
        w.AgentSettings.ChatOpen = false;
        w.Show();
        try
        {
            var everything = w.OpenFiles[0];
            var a1c = everything.Document.Find("Observation/obs-a1c-007").Number;
            w.ShowResource(everything, a1c, "valueQuantity.value");
            Save(w, Path.Combine(dir, "main-window.png"));
            w.ChoosePatient("MRN771030");
            w.Tabs.SelectedIndex = MainWindow.ChartTab;
            Save(w, Path.Combine(dir, "chart.png"));
            w.Tabs.SelectedIndex = MainWindow.ReferencesTab;
            w.ShowResource(everything, everything.Document.Find("Encounter/enc-007").Number, null);
            Save(w, Path.Combine(dir, "references.png"));
            w.FhirPathBox.Text = "Observation.where(component.where(code.coding.code = '8480-6').value.value > 140).select(effective.toString() & '  systolic ' & component.where(code.coding.code = '8480-6').value.value.toString())";
            w.FhirPathScope.SelectedIndex = 1;
            w.RunFhirPath();
            w.Tabs.SelectedIndex = MainWindow.FhirPathTab;
            Save(w, Path.Combine(dir, "fhirpath.png"));
            w.SearchBox.Text = "Observation?code=http://loinc.org|4548-4&date=ge2026-01-01&_sort=-date&_include=Observation:encounter";
            w.RunSearch();
            w.Tabs.SelectedIndex = MainWindow.SearchTab;
            Save(w, Path.Combine(dir, "search.png"));
            w.ShowResource(w.OpenFiles[3], 1, null);
            w.Tabs.SelectedIndex = MainWindow.ProblemsTab;
            Save(w, Path.Combine(dir, "problems.png"));
        }
        finally { w.Close(); }
    });

    [Fact]
    public void Ai_chat() => HeadlessApp.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("FHIR_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var root = Samples.Copy();
        var w = new MainWindow(new[] { "patient-everything.json" }.Select(f => Path.Combine(root, f))) { Width = 1640, Height = 940 };
        w.ChatKeys = (new ApiKeyStore(null, null), new ApiKeyStore(null, null));
        w.AgentSettings.ChatProvider = "OpenAICompatible";
        w.AgentSettings.ChatServerUrl = "http://localhost:1234/v1";
        w.AgentSettings.ChatServerModel = "qwen3-8b";
        w.AgentSettings.WorkingFolder = root;
        w.Show();
        try
        {
            if (!w.ChatHolder.IsVisible) w.ToggleChat();
            var server = new FakeModelServer("http://localhost:1234/v1")
                .Reply(Say("I'll find the patient and read their chart."), Call("c1", "list_patients", new { }))
                .Reply(Call("c2", "patient_chart", new { }))
                .Reply(Call("c3", "search", new { query = "Observation?code=http://loinc.org|4548-4&_sort=-date&_count=1" }))
                .Reply(Say("Showing you the latest HbA1c."), Call("c4", "show_in_view", new { file = "patient-everything.json", resource = "53", path = "valueQuantity.value" }))
                .Reply(Say("His HbA1c has come down at every visit over the year: 8.4% in November 2025 to 6.8% now, a fall of 1.6 points since metformin started. It's still above the lab's 5.6% upper limit, but under the usual 7% goal for type 2 diabetes since September.\n\nBlood pressure has followed: systolic was over 140 at the first three visits and has been under 140 since lisinopril was added. Weight is down 6 kg.\n\nThe names, numbers and dates I read are de-identified stand-ins."));
            var panel = w.Chat!;
            panel.ServerFactory = (_, key) => server.Client(key);
            panel.Input.Text = "How has this patient's diabetes control changed over the year?";
            panel.Send();
            AgentTests.Wait(panel.Running.ContinueWith(_ => true));
            Save(w, Path.Combine(dir, "ai-chat.png"));
            panel.SetupOpen = true;
            Save(w, Path.Combine(dir, "ai-chat-setup.png"));
        }
        finally { w.Close(); }
    });
}
