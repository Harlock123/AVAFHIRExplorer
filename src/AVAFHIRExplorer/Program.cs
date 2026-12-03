using Avalonia;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Mcp;

namespace AVAFHIRExplorer;

internal static class Program
{
    /// <summary>
    /// Starts the explorer. With <c>--mcp</c> it opens no window: it serves the Model Context Protocol for AI agents
    /// instead (see <see cref="McpCommandLine"/> and Agents/AgentMain). With <c>--deidentify INPUT OUTPUT</c> it writes
    /// de-identified copies and exits (see <see cref="DeidentifyCommand"/>).
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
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
