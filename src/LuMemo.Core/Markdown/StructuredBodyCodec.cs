using System.Text;
using System.Text.RegularExpressions;
using LuMemo.Core.Models;

namespace LuMemo.Core.Markdown;

public sealed class EditableTodoItem
{
    public bool IsCompleted { get; set; }
    public string Text { get; set; } = "";
    public string? CompletedDate { get; set; }
}

public sealed class EditableTable
{
    public List<List<string>> Rows { get; set; } = [];

    public int ColumnCount => Rows.Count > 0 ? Rows.Max(r => r.Count) : 0;

    public static EditableTable CreateDefault() => new()
    {
        Rows =
        [
            ["事项", "进度 / 状态", "备注"],
            ["", "", ""]
        ]
    };

    public void NormalizeColumns()
    {
        int cols = Math.Max(1, ColumnCount);
        foreach (var row in Rows)
        {
            while (row.Count < cols)
                row.Add("");
        }
    }
}

public sealed class GalleryImageItem
{
    public string Label { get; set; } = "图1";
    public string RelativePath { get; set; } = "";
}

/// <summary>
/// Clean, human-friendly structured view of a Markdown note body:
/// - Rich prose paragraphs (no raw todo/table/image-block syntax clutter)
/// - Apple-Notes-style circular todo items
/// - Optional customizable grid table (stored as standard GFM pipe table)
/// - Clean gallery images (stored as standard Markdown relative image syntax below a divider)
/// </summary>
public sealed class StructuredNoteBody
{
    public string ProseMarkdown { get; set; } = "";
    public List<EditableTodoItem> Todos { get; set; } = [];
    public EditableTable? Table { get; set; }
    public string TrailingProseMarkdown { get; set; } = "";
    public List<GalleryImageItem> Images { get; set; } = [];
}

public static partial class StructuredBodyCodec
{
    [GeneratedRegex(@"^\s*[-*+]\s*\[(?<mark>[ xX])\]\s*(?<rest>.*)$")]
    private static partial Regex TodoRegex();

    [GeneratedRegex(@"\s*\((?<date>\d{4}-\d{2}-\d{2})\)\s*$")]
    private static partial Regex TrailingDateRegex();

    [GeneratedRegex(@"^\s*!\[(?<alt>[^\]]*)\]\((?<path>[^)\r\n]+)\)\s*$")]
    private static partial Regex StandaloneImageLineRegex();

    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\((?<path>[^)\r\n]+)\)")]
    private static partial Regex InlineImageRegex();

    [GeneratedRegex(@"^\s*\|.*\|\s*$")]
    private static partial Regex PipeRowRegex();

    [GeneratedRegex(@"^\s*\|[\s:\-\|]+\|\s*$")]
    private static partial Regex PipeSeparatorRegex();

    [GeneratedRegex(@"^\s*(---|\*\*\*|___)\s*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^图\d+$")]
    private static partial Regex DefaultFigureLabelRegex();

    [GeneratedRegex(@"\[(?<label>[^\]]+)\]\((?<path>[^)\r\n]+)\)")]
    private static partial Regex AnyInlineLinkRegex();

    public static StructuredNoteBody Parse(string rawBody)
    {
        var result = new StructuredNoteBody();
        if (string.IsNullOrEmpty(rawBody))
            return result;

        var lines = rawBody.Replace("\r\n", "\n").Split('\n');
        var leadingProseLines = new List<string>();
        var trailingProseLines = new List<string>();
        bool seenStructuredBlock = false;
        var seenImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RegisterImage(string path, string? preferredLabel)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            if (!seenImages.Add(path))
                return;

            string label = !string.IsNullOrWhiteSpace(preferredLabel) && !preferredLabel.Equals("screenshot", StringComparison.OrdinalIgnoreCase)
                ? preferredLabel.Trim()
                : $"图{result.Images.Count + 1}";

            result.Images.Add(new GalleryImageItem { Label = label, RelativePath = path.Trim() });
        }

        int i = 0;
        while (i < lines.Length)
        {
            string line = lines[i];

            // 1. Standalone image line -> move cleanly to gallery
            var standaloneImg = StandaloneImageLineRegex().Match(line);
            if (standaloneImg.Success)
            {
                RegisterImage(standaloneImg.Groups["path"].Value, standaloneImg.Groups["alt"].Value);
                i++;
                continue;
            }

            // 2. Todo checkbox line -> extract cleanly into circular Todo list
            var todoMatch = TodoRegex().Match(line);
            if (todoMatch.Success)
            {
                seenStructuredBlock = true;
                bool completed = !string.Equals(todoMatch.Groups["mark"].Value, " ", StringComparison.Ordinal);
                string rest = todoMatch.Groups["rest"].Value;
                string? date = null;
                var dm = TrailingDateRegex().Match(rest);
                if (dm.Success)
                {
                    date = dm.Groups["date"].Value;
                    rest = rest[..dm.Index].TrimEnd();
                }

                result.Todos.Add(new EditableTodoItem
                {
                    IsCompleted = completed,
                    Text = rest,
                    CompletedDate = date
                });
                i++;
                continue;
            }

            // 3. Markdown GFM pipe table (first table becomes the structured editable table)
            if (result.Table == null && PipeRowRegex().IsMatch(line) && i + 1 < lines.Length && PipeSeparatorRegex().IsMatch(lines[i + 1]))
            {
                seenStructuredBlock = true;
                var table = new EditableTable();
                table.Rows.Add(SplitPipeCells(line));
                i += 2; // Skip header + separator row
                while (i < lines.Length && PipeRowRegex().IsMatch(lines[i]))
                {
                    table.Rows.Add(SplitPipeCells(lines[i]));
                    i++;
                }
                table.NormalizeColumns();
                result.Table = table;
                continue;
            }

            // 4. Ignore structural divider right before trailing image gallery
            if (HorizontalRuleRegex().IsMatch(line) && IsOnlyImagesOrBlankAfter(lines, i + 1))
            {
                i++;
                continue;
            }

            var targetProse = seenStructuredBlock ? trailingProseLines : leadingProseLines;

            // 5. Inline image syntax inside prose -> convert to compact inline link [图N](path) & register in gallery
            if (InlineImageRegex().IsMatch(line))
            {
                string rewritten = InlineImageRegex().Replace(line, m =>
                {
                    string path = m.Groups["path"].Value.Trim();
                    string alt = m.Groups["alt"].Value.Trim();
                    RegisterImage(path, alt);
                    var existing = result.Images.First(img => img.RelativePath.Equals(path, StringComparison.OrdinalIgnoreCase));
                    return $"[{existing.Label}]({path})";
                });
                targetProse.Add(rewritten);
                i++;
                continue;
            }

            // Also discover inline links pointing to ./assets/, ../assets/, or ../../assets/ so they appear in the clean gallery
            foreach (Match lm in Regex.Matches(line, @"\[(?<label>[^\]]+)\]\((?<path>(?:\./|\.\./)*assets/[^)\r\n]+)\)"))
            {
                RegisterImage(lm.Groups["path"].Value, lm.Groups["label"].Value);
            }

            targetProse.Add(line);
            i++;
        }

        // Trim leading/trailing empty lines from both prose blocks
        TrimBlankEdges(leadingProseLines);
        TrimBlankEdges(trailingProseLines);

        result.ProseMarkdown = string.Join("\n", leadingProseLines);
        result.TrailingProseMarkdown = string.Join("\n", trailingProseLines);
        NormalizeDefaultFigureNumbers(result);
        return result;
    }

    private static void TrimBlankEdges(List<string> lines)
    {
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0]))
            lines.RemoveAt(0);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
    }

    /// <summary>
    /// If all gallery images use auto-generated "图N" labels and have gaps (e.g. 图2, 图3),
    /// renumbers them sequentially (图1, 图2) and updates matching inline links in ProseMarkdown.
    /// </summary>
    public static void NormalizeDefaultFigureNumbers(StructuredNoteBody body)
    {
        if (body.Images.Count == 0)
            return;

        bool allDefault = body.Images.All(img => string.IsNullOrWhiteSpace(img.Label) || DefaultFigureLabelRegex().IsMatch(img.Label));
        if (!allDefault)
            return;

        var labelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        for (int i = 0; i < body.Images.Count; i++)
        {
            string expected = $"图{i + 1}";
            if (!string.Equals(body.Images[i].Label, expected, StringComparison.Ordinal))
            {
                body.Images[i].Label = expected;
                changed = true;
            }
            labelMap[body.Images[i].RelativePath] = expected;
        }

        if (!changed)
            return;

        if (!string.IsNullOrEmpty(body.ProseMarkdown))
        {
            body.ProseMarkdown = AnyInlineLinkRegex().Replace(body.ProseMarkdown, m =>
            {
                string path = m.Groups["path"].Value.Trim();
                return labelMap.TryGetValue(path, out var newLabel) ? $"[{newLabel}]({path})" : m.Value;
            });
        }

        if (!string.IsNullOrEmpty(body.TrailingProseMarkdown))
        {
            body.TrailingProseMarkdown = AnyInlineLinkRegex().Replace(body.TrailingProseMarkdown, m =>
            {
                string path = m.Groups["path"].Value.Trim();
                return labelMap.TryGetValue(path, out var newLabel) ? $"[{newLabel}]({path})" : m.Value;
            });
        }
    }

    public static string Serialize(StructuredNoteBody body, string lineEnding = "\n")
    {
        string eol = string.IsNullOrEmpty(lineEnding) ? "\n" : lineEnding;
        var sections = new List<string>();

        // 1. Prose text (with rich formatting preserved as clean Markdown / inline span)
        string prose = (body.ProseMarkdown ?? "").Replace("\r\n", "\n").TrimEnd();
        if (!string.IsNullOrWhiteSpace(prose))
            sections.Add(prose);

        // 2. Circular todos serialized as standard Markdown checkboxes
        if (body.Todos.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var todo in body.Todos)
            {
                if (string.IsNullOrWhiteSpace(todo.Text) && !todo.IsCompleted)
                    continue;
                string mark = todo.IsCompleted ? "x" : " ";
                string suffix = todo.IsCompleted && !string.IsNullOrWhiteSpace(todo.CompletedDate)
                    ? $" ({todo.CompletedDate})"
                    : "";
                sb.AppendLine($"- [{mark}] {todo.Text.TrimEnd()}{suffix}");
            }
            string todoBlock = sb.ToString().Replace("\r\n", "\n").TrimEnd();
            if (!string.IsNullOrEmpty(todoBlock))
                sections.Add(todoBlock);
        }

        // 3. Editable table serialized as standard GFM pipe table
        if (body.Table != null && body.Table.Rows.Count > 0)
        {
            body.Table.NormalizeColumns();
            int cols = Math.Max(1, body.Table.ColumnCount);
            var sb = new StringBuilder();

            sb.AppendLine(FormatPipeRow(body.Table.Rows[0], cols));
            sb.AppendLine("| " + string.Join(" | ", Enumerable.Repeat("---", cols)) + " |");
            for (int r = 1; r < body.Table.Rows.Count; r++)
                sb.AppendLine(FormatPipeRow(body.Table.Rows[r], cols));

            sections.Add(sb.ToString().Replace("\r\n", "\n").TrimEnd());
        }

        // 3b. Trailing prose written below todos / table
        string trailing = (body.TrailingProseMarkdown ?? "").Replace("\r\n", "\n").TrimEnd();
        if (!string.IsNullOrWhiteSpace(trailing))
            sections.Add(trailing);

        // 4. Clean image gallery separated by standard Markdown divider
        if (body.Images.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine("---");
            foreach (var img in body.Images)
            {
                string label = string.IsNullOrWhiteSpace(img.Label) ? "图" : img.Label;
                sb.AppendLine($"![{label}]({img.RelativePath})");
            }
            sections.Add(sb.ToString().Replace("\r\n", "\n").TrimEnd());
        }

        string combined = string.Join("\n\n", sections);
        return eol == "\r\n" ? combined.Replace("\n", "\r\n") : combined;
    }

    private static bool IsOnlyImagesOrBlankAfter(string[] lines, int startIndex)
    {
        bool foundImage = false;
        for (int j = startIndex; j < lines.Length; j++)
        {
            if (string.IsNullOrWhiteSpace(lines[j]))
                continue;
            if (StandaloneImageLineRegex().IsMatch(lines[j]))
            {
                foundImage = true;
                continue;
            }
            return false;
        }
        return foundImage;
    }

    private static List<string> SplitPipeCells(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(c => c.Trim().Replace("\\|", "|", StringComparison.Ordinal)).ToList();
    }

    private static string FormatPipeRow(List<string> row, int cols)
    {
        var cells = new List<string>(cols);
        for (int c = 0; c < cols; c++)
        {
            string val = c < row.Count ? row[c] : "";
            val = val.Replace("\r\n", " ").Replace("\n", " ").Replace("|", "\\|").Trim();
            cells.Add(val);
        }
        return "| " + string.Join(" | ", cells) + " |";
    }
}
