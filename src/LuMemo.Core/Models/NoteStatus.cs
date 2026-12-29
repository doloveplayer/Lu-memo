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

    public static NoteStatus ParseOrDefault(string? value, NoteStatus fallback = NoteStatus.InProgress) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "in_progress" => NoteStatus.InProgress,
            "waiting_agent" => NoteStatus.WaitingAgent,
            "waiting_quota" => NoteStatus.WaitingQuota,
            "waiting_review" => NoteStatus.WaitingReview,
            "paused" => NoteStatus.Paused,
            "done" => NoteStatus.Done,
            _ => fallback
        };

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

    public static (string ForegroundHex, string BackgroundHex, string BorderHex, string DotHex) ToBadgePalette(this NoteStatus status) => status switch
    {
        NoteStatus.InProgress => ("#1D4ED8", "#DBEAFE", "#BFDBFE", "#2563EB"),
        NoteStatus.WaitingAgent => ("#0E7490", "#ECFEFF", "#A5F3FC", "#06B6D4"),
        NoteStatus.WaitingQuota => ("#7E22CE", "#F3E8FF", "#E9D5FF", "#9333EA"),
        NoteStatus.WaitingReview => ("#B45309", "#FEF3C7", "#FDE68A", "#F59E0B"),
        NoteStatus.Paused => ("#475569", "#F1F5F9", "#CBD5E1", "#64748B"),
        NoteStatus.Done => ("#15803D", "#DCFCE7", "#BBF7D0", "#22C55E"),
        _ => ("#1D4ED8", "#DBEAFE", "#BFDBFE", "#2563EB")
    };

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
