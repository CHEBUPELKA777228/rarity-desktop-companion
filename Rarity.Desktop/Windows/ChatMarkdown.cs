using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Rarity.Desktop.Windows;

internal static class ChatMarkdown
{
    private static SolidColorBrush Solid(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    private static readonly Brush CodeBlock = Solid(0x0D, 0x0D, 0x11), CodeText = Solid(0xD8, 0xD8, 0xE2);
    private static readonly Brush InlineCode = Solid(0x26, 0x26, 0x2E), InlineCodeText = Solid(0xC9, 0xB8, 0xF5);
    private static readonly Brush QuoteBar = Solid(0x5B, 0x4A, 0x8C), Muted = Solid(0xA1, 0xA1, 0xAF);

    public static FlowDocument Render(string text)
    {
        var document = new FlowDocument { PagePadding = new Thickness(0), FontSize = 14, FontFamily = new FontFamily("Segoe UI") };
        Paragraph? code = null;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("~~~") || line.TrimStart().StartsWith(new string((char)96, 3)))
            {
                if (code != null) code = null;
                else
                {
                    code = new Paragraph { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13, Foreground = CodeText, Background = CodeBlock, Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 6, 0, 8) };
                    document.Blocks.Add(code);
                }
                continue;
            }
            if (code != null)
            {
                if (code.Inlines.Count != 0) code.Inlines.Add(new LineBreak());
                code.Inlines.Add(new Run(line));
                continue;
            }
            var p = new Paragraph { Margin = new Thickness(0, 1, 0, 3) };
            if (line.StartsWith("URL: ", StringComparison.Ordinal) &&
                Uri.TryCreate(line[5..].Trim(), UriKind.Absolute, out var url) &&
                url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0)
            {
                var link = new Hyperlink(new Run(UiText.F($"Открыть ссылку ({url.Host})", "Open link ({0})"))) { NavigateUri = url, ToolTip = url.AbsoluteUri };
                link.RequestNavigate += (_, args) =>
                {
                    args.Handled = true;
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); }
                    catch (System.ComponentModel.Win32Exception) { }
                };
                p.Inlines.Add(link);
                document.Blocks.Add(p);
                continue;
            }
            var value = line;
            var header = Regex.Match(line, @"^(#{1,6})\s+");
            if (header.Success)
            {
                p.FontSize = 21 - header.Groups[1].Length;
                p.FontWeight = FontWeights.SemiBold;
                value = line[header.Length..];
            }
            else if (line.StartsWith("- ") || line.StartsWith("* ")) value = "• " + line[2..];
            else if (line.StartsWith("> ")) { value = line[2..]; p.Margin = new Thickness(4, 2, 0, 2); p.Padding = new Thickness(10, 0, 0, 0); p.BorderBrush = QuoteBar; p.BorderThickness = new Thickness(2, 0, 0, 0); p.Foreground = Muted; }
            foreach (var part in Regex.Split(value, @"(\*\*[^*]+\*\*|\*[^*]+\*|\x60[^\x60]+\x60)"))
            {
                if (part.Length > 4 && part.StartsWith("**") && part.EndsWith("**")) p.Inlines.Add(new Bold(new Run(part[2..^2])));
                else if (part.Length > 2 && part.StartsWith('*') && part.EndsWith('*')) p.Inlines.Add(new Italic(new Run(part[1..^1])));
                else if (part.Length > 2 && part[0] == 96 && part[^1] == 96) p.Inlines.Add(new Run(part[1..^1]) { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13, Foreground = InlineCodeText, Background = InlineCode });
                else p.Inlines.Add(new Run(part));
            }
            document.Blocks.Add(p);
        }
        return document;
    }
}
