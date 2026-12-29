using System.Text.RegularExpressions;

namespace LuMemo.Core.Models;

public sealed class NoteDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string? Project { get; set; }
    public string Title { get; set; } = "未命名便笺";

    private string _statusKey = "in_progress";

    /// <summary>Raw status identifier stored in YAML Front Matter (supports 6 built-in keys + any custom status).</summary>
    public string StatusKey
    {
        get => _statusKey;
        set => _statusKey = string.IsNullOrWhiteSpace(value) ? "in_progress" : value.Trim();
    }

    /// <summary>Typed built-in status helper (setting updates StatusKey automatically).</summary>
    public NoteStatus Status
    {
        get => NoteStatusCodec.ParseOrDefault(_statusKey);
        set => _statusKey = value.ToWireValue();
    }
    public string? Assignee { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public string? NextAction { get; set; }
    public string? BlockedBy { get; set; }
    public DateTimeOffset? RemindAt { get; set; }
    public string? RemindRepeat { get; set; }
    public string? RemindNote { get; set; }
    public string Source { get; set; } = "manual";

    /// <summary>Markdown body text below the YAML Front Matter delimiter.</summary>
    public string Body { get; set; } = "";

    /// <summary>Original file path on disk (inside notes/ or archive/).</summary>
    public string FilePath { get; set; } = "";

    /// <summary>Preserved line ending style ("\n" or "\r\n").</summary>
    public string LineEnding { get; set; } = "\n";

    /// <summary>Raw front-matter lines preserved for lossless patching of unknown fields/comments.</summary>
    public List<string> RawFrontMatterLines { get; set; } = [];

    /// <summary>SHA-256 hex digest of the last known synchronized disk content.</summary>
    public string BaseSha256 { get; set; } = "";

    /// <summary>Raw disk content captured at load/last-sync for 3-way field/body merging.</summary>
    public string BaseRawContent { get; set; } = "";

    /// <summary>True when an external editor/Agent updated this note and user hasn't viewed it yet.</summary>
    public bool HasExternalUpdate { get; set; }

    /// <summary>True when concurrent edits collided and auto-save is paused until user resolves.</summary>
    public bool IsConflictFrozen { get; set; }

    /// <summary>External file content on disk when IsConflictFrozen is true.</summary>
    public string? ConflictExternalContent { get; set; }

    /// <summary>Whether this note is an unassigned draft (project is null or empty).</summary>
    public bool IsDraft => string.IsNullOrWhiteSpace(Project);

    public IReadOnlyList<TodoItemInfo> ExtractTodos() => TodoMarkdownHelper.ExtractTodos(Body);

    public IReadOnlyList<string> ExtractImageRelativePaths() => AttachmentMarkdownHelper.ExtractImagePaths(Body);

    public IReadOnlyList<LinkEntry> ExtractLinks() => AttachmentMarkdownHelper.ExtractLinks(Body);
}

public sealed record TodoItemInfo(int LineIndex, bool IsCompleted, string Text, string? CompletedDate, string RawLine);

public sealed record LinkEntry(string DisplayLabel, string Target, bool IsWebUrl);

public static partial class TodoMarkdownHelper
{
    [GeneratedRegex(@"^(?<indent>\s*[-*+]\s*\[)(?<mark>[ xX])(\]\s*)(?<rest>.*)$")]
    private static partial Regex TodoLineRegex();

    [GeneratedRegex(@"\s*\((?<date>\d{4}-\d{2}-\d{2})\)\s*$")]
    private static partial Regex TrailingDateRegex();

    public static IReadOnlyList<TodoItemInfo> ExtractTodos(string body)
    {
        if (string.IsNullOrEmpty(body))
            return [];

        var lines = body.Replace("\r\n", "\n").Split('\n');
        var list = new List<TodoItemInfo>();
        for (int i = 0; i < lines.Length; i++)
        {
            var m = TodoLineRegex().Match(lines[i]);
            if (!m.Success)
                continue;

            bool isCompleted = !string.Equals(m.Groups["mark"].Value, " ", StringComparison.Ordinal);
            string rest = m.Groups["rest"].Value;
            string? completedDate = null;
            string text = rest;

            var dm = TrailingDateRegex().Match(rest);
            if (dm.Success)
            {
                completedDate = dm.Groups["date"].Value;
                text = rest[..dm.Index].TrimEnd();
            }

            list.Add(new TodoItemInfo(i, isCompleted, text, completedDate, lines[i]));
        }

        return list;
    }

    /// <summary>
    /// Toggles a todo item in place without changing Markdown line order.
    /// Appends (YYYY-MM-DD) when marking completed, removes it when unchecking.
    /// </summary>
    public static string ToggleTodoInPlace(string body, int lineIndex, bool completed, DateOnly? completionDate = null)
    {
        string lineEnding = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = body.Replace("\r\n", "\n").Split('\n');
        if (lineIndex < 0 || lineIndex >= normalized.Length)
            return body;

        var m = TodoLineRegex().Match(normalized[lineIndex]);
        if (!m.Success)
            return body;

        string indent = m.Groups["indent"].Value;
        string rest = m.Groups["rest"].Value;
        string cleanText = TrailingDateRegex().Replace(rest, "").TrimEnd();

        if (completed)
        {
            var d = completionDate ?? DateOnly.FromDateTime(DateTime.Now);
            normalized[lineIndex] = $"{indent}x] {cleanText} ({d:yyyy-MM-dd})";
        }
        else
        {
            normalized[lineIndex] = $"{indent} ] {cleanText}";
        }

        return string.Join(lineEnding, normalized);
    }
}

public static partial class AttachmentMarkdownHelper
{
    [GeneratedRegex(@"!\[[^\]]*\]\((?<path>[^)\r\n]+)\)")]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"(?<!\!)\[(?<label>[^\]]+)\]\((?<target>[^)\r\n]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"(?<!\()(?<url>https?://[^\s<>\)\]]+)")]
    private static partial Regex BareUrlRegex();

    public static IReadOnlyList<string> ExtractImagePaths(string body)
    {
        if (string.IsNullOrEmpty(body))
            return [];

        var results = new List<string>();
        foreach (Match m in ImageRegex().Matches(body))
        {
            var path = m.Groups["path"].Value.Trim();
            if (!string.IsNullOrEmpty(path) && !results.Contains(path, StringComparer.OrdinalIgnoreCase))
                results.Add(path);
        }
        return results;
    }

    public static IReadOnlyList<LinkEntry> ExtractLinks(string body)
    {
        if (string.IsNullOrEmpty(body))
            return [];

        var results = new List<LinkEntry>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in MarkdownLinkRegex().Matches(body))
        {
            var label = m.Groups["label"].Value.Trim();
            var target = m.Groups["target"].Value.Trim();
            if (seenTargets.Add(target))
            {
                bool isWeb = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                          || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                results.Add(new LinkEntry(string.IsNullOrEmpty(label) ? target : label, target, isWeb));
            }
        }

        foreach (Match m in BareUrlRegex().Matches(body))
        {
            var url = m.Groups["url"].Value.TrimEnd('.', ',', ';');
            if (seenTargets.Add(url))
                results.Add(new LinkEntry(url, url, true));
        }

        return results;
    }
}
