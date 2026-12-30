using System.Globalization;
using System.Text.Json.Serialization;

namespace LuMemo.Core.Models;

public enum NoteStatus
{
    InProgress,
    WaitingAgent,
    WaitingQuota,
    WaitingReview,
    Paused,
    Done
}

public sealed class CustomStatusConfig
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("color")]
    public string Color { get; set; } = "#2563EB";
}

public sealed record ResolvedStatusInfo(
    string Key,
    string DisplayName,
    string ForegroundHex,
    string BackgroundHex,
    string BorderHex,
    string DotHex,
    bool IsBuiltIn);

public static class NoteStatusCodec
{
    public static string ToWireValue(this NoteStatus status) => status switch
    {
        NoteStatus.InProgress => "in_progress",
        NoteStatus.WaitingAgent => "waiting_agent",
        NoteStatus.WaitingQuota => "waiting_quota",
        NoteStatus.WaitingReview => "waiting_review",
        NoteStatus.Paused => "paused",
        NoteStatus.Done => "done",
        _ => "in_progress"
    };

    public static bool TryParseBuiltIn(string? value, out NoteStatus status)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "in_progress": status = NoteStatus.InProgress; return true;
            case "waiting_agent": status = NoteStatus.WaitingAgent; return true;
            case "waiting_quota": status = NoteStatus.WaitingQuota; return true;
            case "waiting_review": status = NoteStatus.WaitingReview; return true;
            case "paused": status = NoteStatus.Paused; return true;
            case "done": status = NoteStatus.Done; return true;
            default: status = NoteStatus.InProgress; return false;
        }
    }

    public static NoteStatus ParseOrDefault(string? value, NoteStatus fallback = NoteStatus.InProgress) =>
        TryParseBuiltIn(value, out var parsed) ? parsed : fallback;

    public static string ToDisplayName(this NoteStatus status) => status switch
    {
        NoteStatus.InProgress => "进行中",
        NoteStatus.WaitingAgent => "等待 Agent",
        NoteStatus.WaitingQuota => "等待额度",
        NoteStatus.WaitingReview => "待人工审核",
        NoteStatus.Paused => "已暂停",
        NoteStatus.Done => "已完成",
        _ => "进行中"
    };

    public static (string ForegroundHex, string BackgroundHex, string BorderHex, string DotHex) ToBadgePalette(this NoteStatus status, bool isDark = false)
    {
        string accentHex = status switch
        {
            NoteStatus.InProgress => isDark ? "#0A84FF" : "#007AFF",
            NoteStatus.WaitingAgent => isDark ? "#32ADE6" : "#0891B2",
            NoteStatus.WaitingQuota => isDark ? "#BF5AF2" : "#7C3AED",
            NoteStatus.WaitingReview => isDark ? "#FF9F0A" : "#D97706",
            NoteStatus.Paused => isDark ? "#8E8E93" : "#636366",
            NoteStatus.Done => isDark ? "#30D158" : "#34C759",
            _ => isDark ? "#0A84FF" : "#007AFF"
        };

        return PaletteFromAccentHex(accentHex, isDark);
    }

    public static ResolvedStatusInfo Resolve(string? statusKey, IEnumerable<CustomStatusConfig>? customStatuses) =>
        Resolve(statusKey, customStatuses, isDark: false);

    public static ResolvedStatusInfo Resolve(string? statusKey, IEnumerable<CustomStatusConfig>? customStatuses, bool isDark)
    {
        string key = string.IsNullOrWhiteSpace(statusKey) ? "in_progress" : statusKey.Trim();

        if (TryParseBuiltIn(key, out var builtIn))
        {
            var (fg, bg, border, dot) = builtIn.ToBadgePalette(isDark);
            return new ResolvedStatusInfo(builtIn.ToWireValue(), builtIn.ToDisplayName(), fg, bg, border, dot, IsBuiltIn: true);
        }

        var custom = customStatuses?.FirstOrDefault(c =>
            string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase));

        if (custom != null)
        {
            var (fg, bg, border, dot) = PaletteFromAccentHex(custom.Color, isDark);
            return new ResolvedStatusInfo(custom.Id, custom.Name, fg, bg, border, dot, IsBuiltIn: false);
        }

        // Unknown custom status from an external Agent/editor: preserve display name gracefully
        var fallback = PaletteFromAccentHex(isDark ? "#8E8E93" : "#636366", isDark);
        return new ResolvedStatusInfo(key, key, fallback.ForegroundHex, fallback.BackgroundHex, fallback.BorderHex, fallback.DotHex, IsBuiltIn: false);
    }

    public static (string ForegroundHex, string BackgroundHex, string BorderHex, string DotHex) PaletteFromAccentHex(string? hex, bool isDark = false)
    {
        if (!TryParseHexRgb(hex, out byte r, out byte g, out byte b))
        {
            r = 0x00; g = 0x7A; b = 0xFF;
        }

        if (!isDark)
        {
            // Light theme: soft 88% white tint bg, 68% white border, 20% darkened text, pure accent dot
            string dot = $"#{r:X2}{g:X2}{b:X2}";
            string fg = BlendHex(r, g, b, 0, 0, 0, 0.20);
            string bg = BlendHex(r, g, b, 255, 255, 255, 0.88);
            string border = BlendHex(r, g, b, 255, 255, 255, 0.68);
            return (fg, bg, border, dot);
        }
        else
        {
            // Dark theme: deep #1C1C1E 78% bg, 52% border, lifted 52% white pastel text, lifted highlight dot
            string dot = BlendHex(r, g, b, 255, 255, 255, 0.16);
            string fg = BlendHex(r, g, b, 255, 255, 255, 0.52);
            string bg = BlendHex(r, g, b, 0x1C, 0x1C, 0x1E, 0.78);
            string border = BlendHex(r, g, b, 0x1C, 0x1C, 0x1E, 0.52);
            return (fg, bg, border, dot);
        }
    }

    private static string BlendHex(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2, double t)
    {
        byte r = (byte)Math.Clamp(Math.Round(r1 * (1 - t) + r2 * t), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(g1 * (1 - t) + g2 * t), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(b1 * (1 - t) + b2 * t), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    public static bool TryParseHexRgb(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        string clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6)
            return false;

        return byte.TryParse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
            && byte.TryParse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
            && byte.TryParse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    public static IReadOnlyList<NoteStatus> All { get; } =
    [
        NoteStatus.InProgress,
        NoteStatus.WaitingAgent,
        NoteStatus.WaitingQuota,
        NoteStatus.WaitingReview,
        NoteStatus.Paused,
        NoteStatus.Done
    ];
}
