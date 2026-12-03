using Avalonia;
using Avalonia.Headless;
using AVAFHIRExplorer.Core;

[assembly: AvaloniaTestApplication(typeof(AVAFHIRExplorer.Tests.HeadlessApp))]

namespace AVAFHIRExplorer.Tests;

/// <summary>The headless Avalonia app the window and agent tests run on: one for the whole run, with Skia so frames can be captured.</summary>
public static class HeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>Runs <paramref name="action"/> on the headless UI thread.</summary>
    public static void Run(Action action) =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(HeadlessApp).Assembly)
            .Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
}

/// <summary>The made-up sample files in the repository's samples folder.</summary>
public static class Samples
{
    public static string Folder
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(System.IO.Path.Combine(dir.FullName, "samples", "patient-everything.json"))) return System.IO.Path.Combine(dir.FullName, "samples");
            throw new FileNotFoundException("samples/ wasn't found above the test folder.");
        }
    }

    public static string Path(string name) => System.IO.Path.Combine(Folder, name);

    public static string Text(string name) => File.ReadAllText(Path(name));

    public static FhirFile Load(string name, Deidentifier? d = null) => FhirFile.Load(Path(name), d, name);

    /// <summary>Every sample, relative to the folder.</summary>
    public static IReadOnlyList<string> All =>
        Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).Select(f => System.IO.Path.GetRelativePath(Folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList();

    /// <summary>A copy of the samples in a new temporary folder (agents write into it).</summary>
    public static string Copy()
    {
        var root = Directory.CreateTempSubdirectory("fhir-samples-").FullName;
        foreach (var f in All)
        {
            var to = System.IO.Path.Combine(root, f);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to)!);
            File.Copy(Path(f), to);
        }
        return root;
    }
}
