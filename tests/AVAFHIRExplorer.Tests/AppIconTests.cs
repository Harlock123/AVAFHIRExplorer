using Avalonia.Controls;

namespace AVAFHIRExplorer.Tests;

/// <summary>The app's icon: on every window, in the program, and the Linux desktop entry (install-desktop).</summary>
public sealed class AppIconTests
{
    [Fact]
    public void Every_window_wears_the_icon() => HeadlessApp.Run(() =>
    {
        // The main window, and a plain Window as every dialog (Connect an Agent, the API key) is made: App's style gives each the icon.
        var main = new MainWindow();
        var dialog = new Window { Title = "A dialog" };
        main.Show();
        dialog.Show();
        try
        {
            Assert.NotNull(main.Icon);
            Assert.NotNull(dialog.Icon);
        }
        finally
        {
            dialog.Close();
            main.Close();
        }
    });

    [Fact]
    public void The_program_carries_the_picture_for_the_desktop_entry()
    {
        using var png = typeof(DesktopEntry).Assembly.GetManifestResourceStream("AppIcon.png");
        Assert.NotNull(png);
        var header = new byte[8];
        png.ReadExactly(header);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, header);
    }

    [Fact]
    public void The_entry_runs_the_explorer_on_files_with_its_icon_and_matches_its_window()
    {
        var lines = DesktopEntry.Text("/opt/AVAFHIRExplorer/AVAFHIRExplorer", "/home/me/.local/share/icons/hicolor/512x512/apps/avafhirexplorer.png").Split('\n');
        Assert.Equal("[Desktop Entry]", lines[0]);
        Assert.Contains("Name=AVA FHIR Explorer", lines);
        Assert.Contains("Exec=\"/opt/AVAFHIRExplorer/AVAFHIRExplorer\" %F", lines);
        Assert.Contains("TryExec=/opt/AVAFHIRExplorer/AVAFHIRExplorer", lines);
        Assert.Contains("Icon=/home/me/.local/share/icons/hicolor/512x512/apps/avafhirexplorer.png", lines);
        Assert.Contains("MimeType=application/fhir+json;application/fhir+xml;application/x-ndjson;", lines); // FHIR's own types only: never plain JSON or XML
        Assert.Contains("StartupWMClass=AVAFHIRExplorer", lines);
    }

    [Theory]
    [InlineData("/opt/My Tools/AVAFHIRExplorer", "\"/opt/My Tools/AVAFHIRExplorer\"")]
    [InlineData("/opt/a\"b/AVAFHIRExplorer", "\"/opt/a\\\\\"b/AVAFHIRExplorer\"")]
    [InlineData("/opt/$HOME/AVAFHIRExplorer", "\"/opt/\\\\$HOME/AVAFHIRExplorer\"")]
    [InlineData("/opt/100%/AVAFHIRExplorer", "\"/opt/100%%/AVAFHIRExplorer\"")]
    public void Exec_quotes_the_path_as_the_spec_says(string path, string expected) =>
        Assert.Equal(expected, DesktopEntry.Quote(path));

    [Fact]
    public void Install_writes_the_entry_and_icon_and_uninstall_takes_them_away()
    {
        var home = Directory.CreateTempSubdirectory();
        try
        {
            var written = DesktopEntry.Install(home.FullName, "/opt/AVAFHIRExplorer/AVAFHIRExplorer", [1, 2, 3]);
            Assert.Equal([Path.Combine(home.FullName, "applications", "avafhirexplorer.desktop"),
                          Path.Combine(home.FullName, "icons", "hicolor", "512x512", "apps", "avafhirexplorer.png")], written);
            Assert.Contains("Icon=" + written[1], File.ReadAllText(written[0]));
            DesktopEntry.Install(home.FullName, "/elsewhere/AVAFHIRExplorer", [4]);       // after moving: replaced
            Assert.Contains("TryExec=/elsewhere/AVAFHIRExplorer", File.ReadAllText(written[0]));
            Assert.Equal(written, DesktopEntry.Uninstall(home.FullName));
            Assert.Empty(DesktopEntry.Uninstall(home.FullName));
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public void The_commands_are_recognised_and_the_data_folder_is_xdgs()
    {
        Assert.True(DesktopEntry.IsCommand(["install-desktop"]));
        Assert.True(DesktopEntry.IsCommand(["UNINSTALL-DESKTOP"]));
        Assert.False(DesktopEntry.IsCommand(["--mcp"]));
        Assert.False(DesktopEntry.IsCommand(["samples/patient-everything.json"]));
        Assert.False(DesktopEntry.IsCommand([]));
        Assert.Equal("/data", DesktopEntry.DataHome("/data", "/home/me"));
        Assert.Equal(Path.Combine("/home/me", ".local", "share"), DesktopEntry.DataHome(null, "/home/me"));
        Assert.Equal(Path.Combine("/home/me", ".local", "share"), DesktopEntry.DataHome("relative", "/home/me"));
    }
}
