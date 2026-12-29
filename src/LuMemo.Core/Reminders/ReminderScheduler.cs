using LuMemo.Core.Models;

namespace LuMemo.Core.Reminders;

public enum ReminderRepeat
{
    None,
    Daily,
    Weekdays,
    Weekly
}

public enum SnoozePreset
{
    Minutes15,
    Hours1,
    TomorrowMorning
}

public static class ReminderRepeatCodec
{
    public static ReminderRepeat Parse(string? wire) => wire?.Trim().ToLowerInvariant() switch
    {
        "daily" => ReminderRepeat.Daily,
        "weekdays" => ReminderRepeat.Weekdays,
        "weekly" => ReminderRepeat.Weekly,
        _ => ReminderRepeat.None
    };

    public static string? ToWireValue(this ReminderRepeat repeat) => repeat switch
    {
        ReminderRepeat.Daily => "daily",
        ReminderRepeat.Weekdays => "weekdays",
        ReminderRepeat.Weekly => "weekly",
        _ => null
    };

    public static string ToDisplayName(this ReminderRepeat repeat) => repeat switch
    {
        ReminderRepeat.Daily => "每天",
        ReminderRepeat.Weekdays => "每个工作日",
        ReminderRepeat.Weekly => "每周",
        _ => "不重复"
    };

    public static IReadOnlyList<ReminderRepeat> All { get; } =
    [
        ReminderRepeat.None,
        ReminderRepeat.Daily,
        ReminderRepeat.Weekdays,
        ReminderRepeat.Weekly
    ];
}

/// <summary>
/// Pure, zero-polling, testable note-level reminder scheduling engine.
/// Tracks fired occurrences per (noteId, remindAt) so sleep/wake catch-up fires once.
/// </summary>
public sealed class ReminderScheduler
{
    private readonly Dictionary<string, long> _firedRemindAtUtcTicks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Evaluates active notes and returns notes whose RemindAt &lt;= now and have not yet
    /// been notified for that exact scheduled timestamp.
    /// </summary>
    public List<NoteDocument> EvaluateDueReminders(IEnumerable<NoteDocument> notes, DateTimeOffset now)
    {
        var dueList = new List<NoteDocument>();
        var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var note in notes)
        {
            activeIds.Add(note.Id);
            if (!note.RemindAt.HasValue)
            {
                _firedRemindAtUtcTicks.Remove(note.Id);
                continue;
            }

            var remindAt = note.RemindAt.Value;
            long ticks = remindAt.UtcTicks;

            // If user rescheduled to a different timestamp, re-arm automatically.
            if (_firedRemindAtUtcTicks.TryGetValue(note.Id, out long firedTicks) && firedTicks != ticks)
                _firedRemindAtUtcTicks.Remove(note.Id);

            if (remindAt <= now && !_firedRemindAtUtcTicks.ContainsKey(note.Id))
            {
                _firedRemindAtUtcTicks[note.Id] = ticks;
                dueList.Add(note);
            }
        }

        // Prune removed/archived notes from fired cache
        foreach (var staleId in _firedRemindAtUtcTicks.Keys.Where(id => !activeIds.Contains(id)).ToList())
            _firedRemindAtUtcTicks.Remove(staleId);

        return dueList;
    }

    public void ClearFiredState(string noteId) => _firedRemindAtUtcTicks.Remove(noteId);

    /// <summary>
    /// Computes the exact wait interval until the next upcoming (not yet due) reminder.
    /// Returns null if no future reminders exist, avoiding any idle polling.
    /// </summary>
    public TimeSpan? ComputeNextWaitInterval(IEnumerable<NoteDocument> notes, DateTimeOffset now, TimeSpan? maxInterval = null)
    {
        DateTimeOffset? earliest = null;
        foreach (var note in notes)
        {
            if (!note.RemindAt.HasValue)
                continue;

            var remindAt = note.RemindAt.Value;
            if (remindAt <= now)
            {
                if (!_firedRemindAtUtcTicks.TryGetValue(note.Id, out long firedTicks) || firedTicks != remindAt.UtcTicks)
                    return TimeSpan.Zero;
                continue;
            }

            if (!earliest.HasValue || remindAt < earliest.Value)
                earliest = remindAt;
        }

        if (!earliest.HasValue)
            return null;

        var delta = earliest.Value - now;
        if (delta < TimeSpan.FromMilliseconds(200))
            delta = TimeSpan.FromMilliseconds(200);

        if (maxInterval.HasValue && delta > maxInterval.Value)
            return maxInterval.Value;

        return delta;
    }

    /// <summary>
    /// Computes the next strictly future occurrence after <paramref name="now"/> for a recurring reminder.
    /// Preserves local wall-clock time-of-day across day boundaries.
    /// </summary>
    public static DateTimeOffset? ComputeNextOccurrence(DateTimeOffset currentDue, ReminderRepeat repeat, DateTimeOffset now)
    {
        if (repeat == ReminderRepeat.None)
            return null;

        var candidate = currentDue;
        int guard = 0;
        while (candidate <= now && guard++ < 4000)
        {
            candidate = repeat switch
            {
                ReminderRepeat.Daily => candidate.AddDays(1),
                ReminderRepeat.Weekly => candidate.AddDays(7),
                ReminderRepeat.Weekdays => AdvanceToNextWeekday(candidate),
                _ => candidate.AddDays(1)
            };
        }

        return candidate;
    }

    /// <summary>
    /// Completes/acknowledges a due reminder: advances recurring reminders to next occurrence,
    /// or clears one-shot reminders.
    /// </summary>
    public void AcknowledgeOrAdvance(NoteDocument doc, DateTimeOffset now)
    {
        if (!doc.RemindAt.HasValue)
        {
            ClearFiredState(doc.Id);
            return;
        }

        var repeat = ReminderRepeatCodec.Parse(doc.RemindRepeat);
        if (repeat == ReminderRepeat.None)
        {
            doc.RemindAt = null;
            doc.RemindRepeat = null;
        }
        else
        {
            doc.RemindAt = ComputeNextOccurrence(doc.RemindAt.Value, repeat, now);
        }

        ClearFiredState(doc.Id);
    }

    /// <summary>
    /// Snoozes a reminder by 15 minutes, 1 hour, or tomorrow 09:00 local time.
    /// Preserves any configured repeat rule.
    /// </summary>
    public DateTimeOffset Snooze(NoteDocument doc, SnoozePreset preset, DateTimeOffset now)
    {
        DateTimeOffset next = preset switch
        {
            SnoozePreset.Minutes15 => now.AddMinutes(15),
            SnoozePreset.Hours1 => now.AddHours(1),
            SnoozePreset.TomorrowMorning => new DateTimeOffset(
                now.Date.AddDays(1).AddHours(9),
                now.Offset),
            _ => now.AddMinutes(15)
        };

        // Round seconds cleanly for human-friendly display
        next = new DateTimeOffset(next.Year, next.Month, next.Day, next.Hour, next.Minute, 0, next.Offset);
        doc.RemindAt = next;
        ClearFiredState(doc.Id);
        return next;
    }

    private static DateTimeOffset AdvanceToNextWeekday(DateTimeOffset dt)
    {
        var next = dt.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            next = next.AddDays(1);
        return next;
    }
}
