using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace AVAFHIRExplorer;

public sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // AVAFHIRExplorer [files…] [--real | --deidentify]: opens the files; the switches decide what AI agents see.
            var args = desktop.Args ?? [];
            var window = new MainWindow(args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)))
            {
                ForceDeidentify = args.Contains("--deidentify", StringComparer.OrdinalIgnoreCase),
                RealFromCommandLine = args.Contains("--real", StringComparer.OrdinalIgnoreCase),
            };
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
