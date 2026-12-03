using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AVAFHIRExplorer.Core;
using AVAFHIRExplorer.Mcp;

namespace AVAFHIRExplorer;

/// <summary>
/// Fills a text block with a resource's JSON: property names in the accent colour, strings in the value colour,
/// numbers and true/false/null lighter, punctuation dimmed, and one range (the element selected in the tree)
/// highlighted.
/// </summary>
internal static partial class RawText
{
    [System.Text.RegularExpressions.GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"(?=\\s*:)|\"(?:[^\"\\\\]|\\\\.)*\"|-?\\d+(?:\\.\\d+)?(?:[eE][+-]?\\d+)?|true|false|null|[{}\\[\\],:]")]
    private static partial System.Text.RegularExpressions.Regex Token();

    public static void Fill(InlineCollection inlines, string text, int start, int length, bool json = true)
    {
        inlines.Clear();
        var end = start >= 0 ? start + length : -1;
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in Token().Matches(text))
        {
            if (m.Index > at) Plain(inlines, text[at..m.Index], at, start, end, Look.Text, FontWeight.Normal);
            var t = m.Value;
            var (colour, weight) = !json ? (Look.Text, FontWeight.Normal)
                : t[0] == '"' && m.Index + t.Length < text.Length && NextIsColon(text, m.Index + t.Length) ? (Look.Accent, FontWeight.Normal)
                : t[0] == '"' ? (Look.Value, FontWeight.Normal)
                : t.Length == 1 && "{}[],:".Contains(t[0]) ? (Look.Separator, FontWeight.Normal)
                : (Look.Link, FontWeight.Normal);
            Plain(inlines, t, m.Index, start, end, colour, weight);
            at = m.Index + t.Length;
        }
        if (at < text.Length) Plain(inlines, text[at..], at, start, end, Look.Text, FontWeight.Normal);
    }

    private static bool NextIsColon(string text, int i)
    {
        while (i < text.Length && text[i] is ' ' or '\t') i++;
        return i < text.Length && text[i] == ':';
    }

    /// <summary>Adds a piece of text, with line breaks, split where the highlight starts and ends.</summary>
    private static void Plain(InlineCollection inlines, string piece, int at, int start, int end, IBrush colour, FontWeight weight)
    {
        var lines = piece.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) inlines.Add(new LineBreak());
            if (lines[i].Length > 0) Add(inlines, lines[i], at, start, end, colour, weight);
            at += lines[i].Length + 1;
        }
    }

    /// <summary>Adds a piece of text on one line, split where the highlight starts and ends.</summary>
    private static void Add(InlineCollection inlines, string piece, int at, int start, int end, IBrush colour, FontWeight weight)
    {
        if (start < 0 || end <= at || start >= at + piece.Length)
        {
            inlines.Add(new Run(piece) { Foreground = colour, FontWeight = weight });
            return;
        }
        var a = Math.Max(0, start - at);
        var b = Math.Min(piece.Length, end - at);
        if (a > 0) inlines.Add(new Run(piece[..a]) { Foreground = colour, FontWeight = weight });
        inlines.Add(new Run(piece[a..b]) { Foreground = Look.HighlightText, Background = Look.Highlight, FontWeight = FontWeight.Bold });
        if (b < piece.Length) inlines.Add(new Run(piece[b..]) { Foreground = colour, FontWeight = weight });
    }
}

/// <summary>
/// Draws the view as a picture for agents (render_view, render_checkpoint, the chat's timeline): the title, the tree's
/// first levels with the selected element marked, and the raw text with it highlighted, in a panel of its own inside
/// <paramref name="host"/>, a panel in a window that has no size and clips, so controls take their look but nothing
/// shows on screen.
/// </summary>
public sealed class ViewPainter(Panel host) : IViewPainter
{
    public byte[] Picture(ViewPicture view, double scale)
    {
        var tree = new StackPanel { Spacing = 1, Width = 420 };
        var lines = 0;
        foreach (var root in view.Tree)
        {
            var open = true;
            foreach (var (node, depth) in Walk(root, 0, view.Selected))
            {
                if (depth > 0 && !open) break;
                if (lines++ > 70) break;
                var selected = view.Selected != null && node.Path == view.Selected;
                var name = node.Label;
                var row = new TextBlock
                {
                    Text = new string(' ', depth * 2) + name + (node.Value is { Length: > 0 } v && depth > 0 ? "  = " + (v.Length > 40 ? v[..40] + "…" : v) : ""),
                    FontFamily = Look.Mono,
                    FontSize = 11,
                    Foreground = selected ? Look.HighlightText : depth == 0 ? Look.Accent : Look.Text,
                    Background = selected ? Look.Highlight : null,
                    FontWeight = depth == 0 ? FontWeight.Bold : FontWeight.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                tree.Children.Add(row);
            }
        }
        var raw = new TextBlock { FontFamily = Look.Mono, FontSize = 11, TextWrapping = TextWrapping.NoWrap, Width = 560, ClipToBounds = true };
        // The JSON around the highlight: the resource from its start, or the lines around the element.
        var (text, offset) = Around(view.Raw, view.HighlightStart, 70);
        RawText.Fill(raw.Inlines!, text, view.HighlightStart - offset, view.HighlightLength);
        var header = new StackPanel { Spacing = 2 };
        header.Children.Add(new TextBlock { Text = view.Title, FontSize = 14, FontWeight = FontWeight.Bold, Foreground = Look.Text });
        foreach (var n in view.Notes) header.Children.Add(new TextBlock { Text = n, FontSize = 11, Foreground = Look.Warning });
        var body = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            Children = { tree, new Border { Background = Look.Sheet, Padding = new Thickness(8), Child = raw, VerticalAlignment = VerticalAlignment.Top } },
        };
        var frame = new Border
        {
            Background = Look.Window,
            Padding = new Thickness(14),
            Child = new StackPanel { Spacing = 10, Children = { header, body } },
        };
        var scaled = new LayoutTransformControl { Child = frame, LayoutTransform = new ScaleTransform(scale, scale) };
        var stage = new Canvas();
        stage.Children.Add(scaled);
        host.Children.Add(stage);
        try
        {
            scaled.Measure(Size.Infinity);
            var want = scaled.DesiredSize;
            scaled.Arrange(new Rect(want));
            scaled.UpdateLayout();
            var pixels = new PixelSize(Math.Max(1, (int)Math.Ceiling(want.Width)), Math.Max(1, (int)Math.Ceiling(want.Height)));
            using var bitmap = new RenderTargetBitmap(pixels, new Vector(96, 96));
            bitmap.Render(scaled);
            using var png = new MemoryStream();
            bitmap.Save(png);
            return png.ToArray();
        }
        finally
        {
            stage.Children.Clear();
            host.Children.Remove(stage);
        }
    }

    /// <summary>Up to <paramref name="lines"/> lines of text, starting a little before <paramref name="at"/>.</summary>
    private static (string Text, int Offset) Around(string text, int at, int lines)
    {
        if (at < 0) at = 0;
        var start = at;
        for (var back = 0; start > 0 && back < 4; back++) start = text.LastIndexOf('\n', start - 1) is var i and >= 0 ? i : 0;
        if (start > 0) start++;
        var end = start;
        for (var n = 0; n < lines && end < text.Length; n++) end = text.IndexOf('\n', end + 1) is var j and >= 0 ? j : text.Length;
        return (text[start..end], start);
    }

    /// <summary>The resource and its elements, opened down to the selected element.</summary>
    private static IEnumerable<(TreeNode Node, int Depth)> Walk(TreeNode n, int depth, string? selected)
    {
        yield return (n, depth);
        foreach (var c in n.Children)
        {
            if (depth >= 1 && (selected == null || !(selected == c.Path || selected.StartsWith(c.Path + ".", StringComparison.Ordinal) || selected.StartsWith(c.Path + "[", StringComparison.Ordinal)))) continue;
            foreach (var x in Walk(c, depth + 1, selected)) yield return x;
        }
    }
}
