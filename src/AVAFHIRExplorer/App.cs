using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace AVAFHIRExplorer;

public sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        // Every window (the main one, the chat's, every dialog) wears the app's icon, so a new one does too.
        Styles.Add(new Style(x => x.Is<Window>())
        {
            Setters = { new Setter(Window.IconProperty, new WindowIcon(AssetLoader.Open(new Uri("avares://AVAFHIRExplorer/Assets/Icon/AppIcon.ico")))) },
        });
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
