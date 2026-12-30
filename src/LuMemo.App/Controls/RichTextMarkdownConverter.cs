using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using LuMemo.App.Services;

namespace LuMemo.App.Controls;

/// <summary>
/// Converts cleanly between WPF FlowDocument (native rich text: bold, italic, strikethrough,
/// font size, color, inline clickable image/file pills) and clean Markdown prose.
/// Keeps Markdown as Single Source of Truth while hiding raw Markdown syntax from humans.
/// </summary>
public static partial class RichTextMarkdownConverter
{
    public const double DefaultFontSize = 13.5;
    public const string DefaultColorHex = "#2C2C2E";

    // Plain string Tag encoding ("img|<label>|<target>" or "link|<label>|<target>")
    // MUST remain a plain System.String so WPF RichTextBox's XamlWriter undo serializer never throws!
    private static string EncodeTag(string label, string target, bool isImageLink) =>
        $"{(isImageLink ? "img" : "link")}|{label.Replace("|", " ")}|{target}";

    private static bool TryDecodeTag(object? tagObj, out string label, out string target, out bool isImageLink)
    {
        label = "";
        target = "";
        isImageLink = false;
        if (tagObj is not string s)
            return false;

        int first = s.IndexOf('|');
        if (first <= 0) return false;
        int second = s.IndexOf('|', first + 1);
        if (second <= first) return false;

        isImageLink = s[..first].Equals("img", StringComparison.Ordinal);
        label = s[(first + 1)..second];
        target = s[(second + 1)..];
        return target.Length > 0;
    }

    [GeneratedRegex(@"^(?<hashes>#{1,3})\s+(?<text>.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(
        @"(?<spanOpen><span\s+style=""(?<style>[^""]+)"">(?<spanText>.*?)</span>)" +
        @"|(?<link>\[(?<label>[^\]]+)\]\((?<target>[^)\r\n]+)\))" +
        @"|(?<bold>\*\*(?<boldText>[^*]+)\*\*)" +
        @"|(?<strike>~~(?<strikeText>[^~]+)~~)" +
        @"|(?<italic>(?<!\*)\*(?<italicText>[^*\r\n]+)\*(?!\*))",
        RegexOptions.Singleline)]
    private static partial Regex InlineTokenRegex();

    public static FlowDocument MarkdownToFlowDocument(
        string proseMarkdown,
        Action<string> onOpenTarget)
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = DefaultFontSize,
            Foreground = ThemeManager.GetBrush("TextBody", DefaultColorHex),
            PagePadding = new Thickness(0)
        };

        if (string.IsNullOrEmpty(proseMarkdown))
        {
            doc.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 5), LineHeight = 22 });
            return doc;
        }

        var lines = proseMarkdown.Replace("\r\n", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            var para = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 5),
                LineHeight = 22
            };

            string line = rawLine;
            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                int level = heading.Groups["hashes"].Value.Length;
                var run = new Run(heading.Groups["text"].Value.Trim())
                {
                    FontWeight = FontWeights.Bold,
                    FontSize = level == 1 ? 17 : (level == 2 ? 15.5 : 14.5),
                    Foreground = ThemeManager.GetBrush("TextPrimary", "#0F172A")
                };
                para.Inlines.Add(run);
            }
            else if (!string.IsNullOrEmpty(line))
            {
                AppendParsedInlines(para.Inlines, line, onOpenTarget);
            }

            doc.Blocks.Add(para);
        }

        return doc;
    }

    public static string FlowDocumentToMarkdown(FlowDocument doc)
    {
        var lines = new List<string>();
        foreach (var block in doc.Blocks)
        {
            if (block is Paragraph para)
            {
                var sb = new StringBuilder();
                foreach (var inline in para.Inlines)
                    SerializeInline(inline, sb);
                lines.Add(sb.ToString());
            }
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);

        return string.Join("\n", lines);
    }

    public static Border CreateLinkChipBorder(string label, string target, bool isImageLink, Action<string> onOpenTarget)
    {
        var tb = new TextBlock
        {
            Text = isImageLink ? label : $"↗ {label}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(2, 0, 2, 0),
            Cursor = Cursors.Hand,
            Tag = EncodeTag(label, target, isImageLink),
            ToolTip = isImageLink ? $"点击用系统照片查看器打开 ({label})" : $"点击打开：{target}",
            Child = tb
        };
        border.SetResourceReference(Border.BackgroundProperty, isImageLink ? "AccentBg" : "BgSubtle");
        border.SetResourceReference(Border.BorderBrushProperty, isImageLink ? "AccentBorder" : "BorderOuter");

        string capturedTarget = target;
        border.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            onOpenTarget(capturedTarget);
        };

        return border;
    }

    /// <summary>
    /// Refreshes heading foregrounds in an already-loaded FlowDocument when switching Light/Dark theme
    /// while preserving user-specified custom span colors and unsaved edits.
    /// </summary>
    public static void RefreshDocumentThemeBrushes(FlowDocument doc)
    {
        doc.Foreground = ThemeManager.GetBrush("TextBody", DefaultColorHex);
        var primaryBrush = ThemeManager.GetBrush("TextPrimary", "#1D1D1F");
        foreach (var block in doc.Blocks)
        {
            if (block is Paragraph para)
            {
                foreach (var inline in para.Inlines)
                {
                    if (inline is Run run && run.FontWeight >= FontWeights.Bold && run.FontSize >= 14.4
                        && run.Foreground is SolidColorBrush scb)
                    {
                        string hex = $"#{scb.Color.R:X2}{scb.Color.G:X2}{scb.Color.B:X2}";
                        if (IsDefaultThemeTextHex(hex))
                            run.Foreground = primaryBrush;
                    }
                }
            }
        }
    }

    private static bool IsDefaultThemeTextHex(string hex) =>
        hex.Equals(DefaultColorHex, StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#000000", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#0F172A", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#1E293B", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#1D1D1F", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#1C1C1E", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#2C2C2E", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#E2E8F0", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#E5E5EA", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#F1F5F9", StringComparison.OrdinalIgnoreCase)
        || hex.Equals("#F5F5F7", StringComparison.OrdinalIgnoreCase);

    public static InlineUIContainer CreateCompactLinkChip(string label, string target, bool isImageLink, Action<string> onOpenTarget) =>
        new(CreateLinkChipBorder(label, target, isImageLink, onOpenTarget))
        {
            BaselineAlignment = BaselineAlignment.Center
        };

    public static void InsertChipAt(TextPointer insertionPosition, string label, string target, bool isImageLink, Action<string> onOpenTarget)
    {
        var pos = insertionPosition.GetInsertionPosition(LogicalDirection.Forward);
        var border = CreateLinkChipBorder(label, target, isImageLink, onOpenTarget);
        var container = new InlineUIContainer(border, pos)
        {
            BaselineAlignment = BaselineAlignment.Center
        };
        container.ElementEnd.InsertTextInRun(" ");
    }

    /// <summary>
    /// Recursively removes all inline image link chips pointing to the given relative asset path
    /// (including chips nested inside formatting Spans) and collapses paragraphs that become empty
    /// so deleting an image leaves neither stale tags nor blank gap lines.
    /// </summary>
    public static int RemoveInlineImageChips(FlowDocument doc, string relativePath)
    {
        int removed = 0;
        var emptyParagraphsToRemove = new List<Paragraph>();

        foreach (var block in doc.Blocks.ToList())
        {
            if (block is Paragraph para)
            {
                int removedInPara = RemoveChipsFromCollection(para.Inlines, relativePath);
                removed += removedInPara;
                if (removedInPara > 0 && IsParagraphVisuallyEmpty(para))
                    emptyParagraphsToRemove.Add(para);
            }
        }

        foreach (var emptyPara in emptyParagraphsToRemove)
        {
            if (doc.Blocks.Count > 1)
                doc.Blocks.Remove(emptyPara);
        }

        return removed;
    }

    /// <summary>
    /// Updates visible label text, Tag, and ToolTip of all inline image chips in-place
    /// when images are renumbered (e.g. 图2/图3 -> 图1/图2 after deleting 图1).
    /// </summary>
    public static void RelabelInlineImageChips(FlowDocument doc, IReadOnlyDictionary<string, string> pathToNewLabel)
    {
        foreach (var block in doc.Blocks)
        {
            if (block is Paragraph para)
                RelabelChipsInCollection(para.Inlines, pathToNewLabel);
        }
    }

    private static void RelabelChipsInCollection(InlineCollection inlines, IReadOnlyDictionary<string, string> pathToNewLabel)
    {
        foreach (var inline in inlines)
        {
            if (inline is InlineUIContainer container
                && container.Child is Border border
                && TryDecodeTag(border.Tag, out _, out var target, out bool isImage)
                && isImage
                && pathToNewLabel.TryGetValue(target, out var newLabel))
            {
                border.Tag = EncodeTag(newLabel, target, isImageLink: true);
                border.ToolTip = $"点击用系统照片查看器打开 ({newLabel})";
                if (border.Child is TextBlock tb)
                    tb.Text = newLabel;
            }
            else if (inline is Span span)
            {
                RelabelChipsInCollection(span.Inlines, pathToNewLabel);
            }
        }
    }

    private static bool IsParagraphVisuallyEmpty(Paragraph para)
    {
        foreach (var inline in para.Inlines)
        {
            if (!IsInlineVisuallyEmpty(inline))
                return false;
        }
        return true;
    }

    private static bool IsInlineVisuallyEmpty(Inline inline) => inline switch
    {
        Run run => string.IsNullOrWhiteSpace(run.Text),
        Span span => span.Inlines.All(IsInlineVisuallyEmpty),
        LineBreak => true,
        _ => false
    };

    private static int RemoveChipsFromCollection(InlineCollection inlines, string relativePath)
    {
        int removed = 0;
        var toRemove = new List<Inline>();

        foreach (var inline in inlines.ToList())
        {
            if (inline is InlineUIContainer container
                && container.Child is FrameworkElement fe
                && TryDecodeTag(fe.Tag, out _, out var target, out _)
                && string.Equals(target, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                toRemove.Add(inline);
            }
            else if (inline is Span span)
            {
                removed += RemoveChipsFromCollection(span.Inlines, relativePath);
            }
        }

        foreach (var item in toRemove)
        {
            if (item.NextInline is Run nextRun && nextRun.Text == " ")
                inlines.Remove(nextRun);
            inlines.Remove(item);
            removed++;
        }

        return removed;
    }

    private static void AppendParsedInlines(InlineCollection targetInlines, string text, Action<string> onOpenTarget)
    {
        int pos = 0;
        foreach (Match m in InlineTokenRegex().Matches(text))
        {
            if (m.Index > pos)
                targetInlines.Add(new Run(text[pos..m.Index]));

            if (m.Groups["spanOpen"].Success)
            {
                string style = m.Groups["style"].Value;
                string inner = m.Groups["spanText"].Value;
                var run = new Run(inner);
                ApplySpanStyle(run, style);
                targetInlines.Add(run);
            }
            else if (m.Groups["link"].Success)
            {
                string label = m.Groups["label"].Value;
                string target = m.Groups["target"].Value;
                bool isAssetImg = target.Contains("/assets/", StringComparison.OrdinalIgnoreCase)
                                  || target.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
                                  || target.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                                  || target.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                                  || target.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
                targetInlines.Add(CreateCompactLinkChip(label, target, isAssetImg, onOpenTarget));
            }
            else if (m.Groups["bold"].Success)
            {
                targetInlines.Add(new Run(m.Groups["boldText"].Value) { FontWeight = FontWeights.Bold });
            }
            else if (m.Groups["strike"].Success)
            {
                targetInlines.Add(new Run(m.Groups["strikeText"].Value) { TextDecorations = TextDecorations.Strikethrough });
            }
            else if (m.Groups["italic"].Success)
            {
                targetInlines.Add(new Run(m.Groups["italicText"].Value) { FontStyle = FontStyles.Italic });
            }

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
            targetInlines.Add(new Run(text[pos..]));
    }

    private static void ApplySpanStyle(Run run, string style)
    {
        foreach (var part in style.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int idx = part.IndexOf(':');
            if (idx <= 0) continue;
            string prop = part[..idx].Trim().ToLowerInvariant();
            string val = part[(idx + 1)..].Trim();

            switch (prop)
            {
                case "color":
                    try { run.Foreground = BrushFromHex(val); } catch { }
                    break;
                case "font-size":
                    string num = val.Replace("px", "", StringComparison.OrdinalIgnoreCase).Trim();
                    if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) && px is >= 9 and <= 36)
                        run.FontSize = px;
                    break;
                case "font-weight" when val.Equals("bold", StringComparison.OrdinalIgnoreCase):
                    run.FontWeight = FontWeights.Bold;
                    break;
                case "font-style" when val.Equals("italic", StringComparison.OrdinalIgnoreCase):
                    run.FontStyle = FontStyles.Italic;
                    break;
                case "text-decoration" when val.Contains("line-through", StringComparison.OrdinalIgnoreCase):
                    run.TextDecorations = TextDecorations.Strikethrough;
                    break;
            }
        }
    }

    private static void SerializeInline(Inline inline, StringBuilder sb)
    {
        switch (inline)
        {
            case InlineUIContainer container when container.Child is FrameworkElement fe
                && TryDecodeTag(fe.Tag, out var label, out var target, out _):
                sb.Append($"[{label}]({target})");
                break;

            case Span span:
                foreach (var child in span.Inlines)
                    SerializeInline(child, sb);
                break;

            case Run run:
                SerializeRun(run, sb);
                break;

            case LineBreak:
                sb.Append('\n');
                break;
        }
    }

    private static void SerializeRun(Run run, StringBuilder sb)
    {
        string text = run.Text;
        if (string.IsNullOrEmpty(text))
            return;

        bool isBold = run.FontWeight >= FontWeights.SemiBold;
        bool isItalic = run.FontStyle == FontStyles.Italic;
        bool isStrike = run.TextDecorations != null && run.TextDecorations.Contains(TextDecorations.Strikethrough[0]);

        string? colorHex = null;
        if (run.Foreground is SolidColorBrush brush)
        {
            var c = brush.Color;
            string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (!IsDefaultThemeTextHex(hex))
            {
                colorHex = hex;
            }
        }

        double? customSize = Math.Abs(run.FontSize - DefaultFontSize) >= 0.8 ? Math.Round(run.FontSize, 1) : null;

        // If custom color or custom font size is used, wrap cleanly in a standard inline HTML span
        if (colorHex != null || customSize != null)
        {
            var styles = new List<string>();
            if (colorHex != null) styles.Add($"color:{colorHex}");
            if (customSize != null) styles.Add($"font-size:{customSize.Value.ToString(CultureInfo.InvariantCulture)}px");
            if (isBold) styles.Add("font-weight:bold");
            if (isItalic) styles.Add("font-style:italic");
            if (isStrike) styles.Add("text-decoration:line-through");
            sb.Append($"<span style=\"{string.Join(";", styles)}\">{text}</span>");
            return;
        }

        if (isStrike) text = $"~~{text}~~";
        if (isItalic) text = $"*{text}*";
        if (isBold) text = $"**{text}**";
        sb.Append(text);
    }

    public static SolidColorBrush BrushFromHex(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));
}
