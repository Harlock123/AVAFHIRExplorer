using Avalonia;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Mcp;

namespace AVAFHIRExplorer;

internal static class Program
{
    /// <summary>
    /// Starts the explorer. With <c>--mcp</c> it opens no window: it serves the Model Context Protocol for AI agents
    /// instead (see <see cref="McpCommandLine"/> and Agents/AgentMain). With <c>--deidentify INPUT OUTPUT</c> it writes
    /// de-identified copies and exits (see <see cref="DeidentifyCommand"/>). With <c>install-desktop</c> or
    /// <c>uninstall-desktop</c> it puts itself in the Linux app launcher, or takes itself out (see <see cref="DesktopEntry"/>).
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // Linux: put the explorer in the app launcher, with its icon (or take it out); no window opens.
        if (DesktopEntry.IsCommand(args)) return DesktopEntry.Run(args[0].ToLowerInvariant(), Console.Out, Console.Error);
        if (McpCommandLine.Wanted(args)) return Agents.AgentMain.Run(args);
        if (DeidentifyCommand.Wanted(args)) return DeidentifyCommand.Run(args, Console.Out, Console.Error);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}
