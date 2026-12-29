using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LuMemo.Core.Models;

namespace LuMemo.Core.Markdown;

/// <summary>
/// Lossless UTF-8 Markdown + YAML Front Matter parser and patch serializer.
/// Preserves unknown YAML keys, comments, multiline blocks, key ordering, and body formatting.
/// </summary>
public static class FrontMatterCodec
{
    public static string ComputeSha256(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static NoteDocument Parse(string rawContent, string filePath)
    {
        string lineEnding = rawContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string normalized = rawContent.Replace("\r\n", "\n");
        string fallbackId = Path.GetFileNameWithoutExtension(filePath);

        var doc = new NoteDocument
        {
            Id = fallbackId,
            Title = fallbackId,
            FilePath = filePath,
            LineEnding = lineEnding,
            BaseSha256 = ComputeSha256(rawContent),
            BaseRawContent = rawContent
        };

        var lines = normalized.Split('\n');
        int bodyStartIndex = 0;

        if (lines.Length >= 3 && lines[0].Trim() == "---")
        {
            int closingIndex = -1;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == "---")
                {
                    closingIndex = i;
                    break;
                }
            }

            if (closingIndex > 0)
            {
                var fmLines = lines[1..closingIndex].ToList();
                doc.RawFrontMatterLines = fmLines;
                ApplyFrontMatterFields(doc, fmLines);

                bodyStartIndex = closingIndex + 1;
                // Consume a single blank separator line right after closing --- if present
                if (bodyStartIndex < lines.Length && lines[bodyStartIndex].Length == 0)
                    bodyStartIndex++;
            }
        }

        string bodyNormalized = bodyStartIndex < lines.Length
            ? string.Join("\n", lines[bodyStartIndex..])
            : "";

        doc.Body = lineEnding == "\r\n" ? bodyNormalized.Replace("\n", "\r\n") : bodyNormalized;

        if (string.IsNullOrWhiteSpace(doc.Id))
            doc.Id = fallbackId;
        if (string.IsNullOrWhiteSpace(doc.Title))
            doc.Title = doc.Id;

        return doc;
    }

    /// <summary>
    /// Serializes a NoteDocument while preserving all unknown YAML keys, comments,
    /// multiline blocks, original key ordering, and line-ending style.
    /// </summary>
    public static string Serialize(NoteDocument doc)
    {
        string eol = string.IsNullOrEmpty(doc.LineEnding) ? "\n" : doc.LineEnding;

        var desiredFields = new List<(string Key, string EncodedValue)>
        {
            ("schema_version", doc.SchemaVersion.ToString(CultureInfo.InvariantCulture)),
            ("id", EncodeScalar(doc.Id, forceQuote: false)),
            ("project", string.IsNullOrWhiteSpace(doc.Project) ? "null" : EncodeScalar(doc.Project, forceQuote: false)),
            ("title", EncodeScalar(doc.Title, forceQuote: false)),
            ("status", EncodeScalar(doc.StatusKey, forceQuote: false)),
            ("assignee", string.IsNullOrWhiteSpace(doc.Assignee) ? "null" : EncodeScalar(doc.Assignee, forceQuote: false)),
            ("updated_at", $"\"{doc.UpdatedAt:yyyy-MM-ddTHH:mm:sszzz}\""),
            ("next_action", string.IsNullOrWhiteSpace(doc.NextAction) ? "null" : EncodeScalar(doc.NextAction, forceQuote: true)),
            ("blocked_by", string.IsNullOrWhiteSpace(doc.BlockedBy) ? "null" : EncodeScalar(doc.BlockedBy, forceQuote: true)),
            ("remind_at", doc.RemindAt.HasValue ? $"\"{doc.RemindAt.Value:yyyy-MM-ddTHH:mm:sszzz}\"" : "null"),
            ("source", string.IsNullOrWhiteSpace(doc.Source) ? "manual" : EncodeScalar(doc.Source, forceQuote: false))
        };

        bool hasRemindRepeatInRaw = doc.RawFrontMatterLines.Any(l => TryExtractTopLevelKey(l, out var k) && k == "remind_repeat");
        if (hasRemindRepeatInRaw || !string.IsNullOrWhiteSpace(doc.RemindRepeat))
        {
            desiredFields.Insert(desiredFields.Count - 1, (
                "remind_repeat",
                string.IsNullOrWhiteSpace(doc.RemindRepeat) ? "null" : EncodeScalar(doc.RemindRepeat, forceQuote: false)));
        }

        bool hasRemindNoteInRaw = doc.RawFrontMatterLines.Any(l => TryExtractTopLevelKey(l, out var k) && k == "remind_note");
        if (hasRemindNoteInRaw || !string.IsNullOrWhiteSpace(doc.RemindNote))
        {
            desiredFields.Insert(desiredFields.Count - 1, (
                "remind_note",
                string.IsNullOrWhiteSpace(doc.RemindNote) ? "null" : EncodeScalar(doc.RemindNote, forceQuote: true)));
        }

        var desiredMap = desiredFields.ToDictionary(x => x.Key, x => x.EncodedValue, StringComparer.Ordinal);
        var patchedLines = new List<string>();
        var emittedKeys = new HashSet<string>(StringComparer.Ordinal);

        if (doc.RawFrontMatterLines.Count > 0)
        {
            foreach (var line in doc.RawFrontMatterLines)
            {
                if (TryExtractTopLevelKey(line, out var key) && desiredMap.TryGetValue(key, out var encoded))
                {
                    patchedLines.Add($"{key}: {encoded}");
                    emittedKeys.Add(key);
                }
                else
                {
                    // Preserve unknown keys, nested YAML lines, comments, and blank lines untouched.
                    patchedLines.Add(line);
                }
            }
        }

        // Append any required standard fields not already present in the original front matter.
        foreach (var (key, encoded) in desiredFields)
        {
            if (emittedKeys.Add(key))
                patchedLines.Add($"{key}: {encoded}");
        }

        var sb = new StringBuilder();
        sb.Append("---").Append(eol);
        foreach (var line in patchedLines)
            sb.Append(line).Append(eol);
        sb.Append("---").Append(eol);

        string normalizedBody = (doc.Body ?? "").Replace("\r\n", "\n");
        if (!string.IsNullOrEmpty(normalizedBody))
        {
            sb.Append(eol);
            sb.Append(eol == "\r\n" ? normalizedBody.Replace("\n", "\r\n") : normalizedBody);
        }

        return sb.ToString();
    }

    private static void ApplyFrontMatterFields(NoteDocument doc, IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (!TryParseTopLevelKeyValue(line, out var key, out var rawValue))
                continue;

            string? value = DecodeScalar(rawValue);
            switch (key)
            {
                case "schema_version":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                        doc.SchemaVersion = ver;
                    break;
                case "id":
                    if (!string.IsNullOrWhiteSpace(value))
                        doc.Id = value;
                    break;
                case "project":
                    doc.Project = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case "title":
                    if (!string.IsNullOrWhiteSpace(value))
                        doc.Title = value;
                    break;
                case "status":
                    if (!string.IsNullOrWhiteSpace(value))
                        doc.StatusKey = value;
                    break;
                case "assignee":
                    doc.Assignee = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case "updated_at":
                    if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var upd))
                        doc.UpdatedAt = upd;
                    break;
                case "next_action":
                    doc.NextAction = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case "blocked_by":
                    doc.BlockedBy = string.IsNullOrWhiteSpace(value) ? null : value;
                    break;
                case "remind_at":
                    if (!string.IsNullOrWhiteSpace(value) &&
                        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var rem))
                    {
                        doc.RemindAt = rem;
                    }
                    else
                    {
                        doc.RemindAt = null;
                    }
                    break;
                case "remind_repeat":
                    doc.RemindRepeat = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
                    break;
                case "remind_note":
                    doc.RemindNote = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                    break;
                case "source":
                    doc.Source = string.IsNullOrWhiteSpace(value) ? "manual" : value;
                    break;
            }
        }
    }

    private static bool TryExtractTopLevelKey(string line, out string key)
    {
        key = "";
        if (string.IsNullOrEmpty(line) || char.IsWhiteSpace(line[0]) || line[0] == '#')
            return false;

        int colon = line.IndexOf(':');
        if (colon <= 0)
            return false;

        key = line[..colon].Trim();
        return key.Length > 0;
    }

    private static bool TryParseTopLevelKeyValue(string line, out string key, out string rawValue)
    {
        key = "";
        rawValue = "";
        if (!TryExtractTopLevelKey(line, out key))
            return false;

        int colon = line.IndexOf(':');
        rawValue = colon + 1 < line.Length ? line[(colon + 1)..].Trim() : "";
        return true;
    }

    private static string? DecodeScalar(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase) || raw == "~")
            return null;

        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var inner = raw[1..^1];
            return inner
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return raw;
    }

    private static string EncodeScalar(string value, bool forceQuote)
    {
        string clean = value.Replace("\r\n", " ").Replace("\n", " ");
        bool needsQuote = forceQuote
            || clean.Length == 0
            || clean.StartsWith(' ')
            || clean.EndsWith(' ')
            || clean.Contains(": ", StringComparison.Ordinal)
            || clean.Contains('#')
            || clean.Contains('"')
            || clean.Contains('\'')
            || clean[0] is '[' or '{' or '*' or '&' or '!' or '|' or '>' or '%' or '@' or '`' or '-' or '?'
            || string.Equals(clean, "null", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "false", StringComparison.OrdinalIgnoreCase);

        if (!needsQuote)
            return clean;

        string escaped = clean
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }
}
