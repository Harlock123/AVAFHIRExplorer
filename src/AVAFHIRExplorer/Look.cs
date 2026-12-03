using Avalonia.Media;

namespace AVAFHIRExplorer;

/// <summary>The colours and fonts the window is drawn in: dark, as the other AVA explorers, with element names in teal.</summary>
internal static class Look
{
    public static readonly IBrush Window = Brush("#14161B");
    public static readonly IBrush Bar = Brush("#1B1E25");
    public static readonly IBrush Border = Brush("#2D323D");
    public static readonly IBrush Heading = Brush("#8C93A1");
    public static readonly IBrush Text = Brush("#DDE1E8");
    public static readonly IBrush Dim = Brush("#7D8594");
    public static readonly IBrush Accent = Brush("#7FD1C7");
    public static readonly IBrush Value = Brush("#F2D18B");
    public static readonly IBrush Separator = Brush("#6E7686");
    public static readonly IBrush Highlight = Brush("#5A4A12");
    public static readonly IBrush HighlightText = Brush("#FFF3C4");
    public static readonly IBrush Error = Brush("#FF7A7A");
    public static readonly IBrush Warning = Brush("#F2B66D");
    public static readonly IBrush Sheet = Brush("#101217");
    public static readonly IBrush Link = Brush("#8DB8FF");
    public static readonly IBrush Server = Brush("#C3A6FF");
    public static readonly IBrush Good = Brush("#8FD694");
    public static readonly IBrush Band = Brush("#1E3A34");
    public static readonly IBrush Card = Brush("#1A1D24");

    /// <summary>A fixed-width face, with fallbacks on every platform.</summary>
    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, Courier New, monospace");

    public const double FontSize = 13;
    public const double SmallestFont = 8;
    public const double BiggestFont = 28;

    private static SolidColorBrush Brush(string colour) => new(Color.Parse(colour));
}
