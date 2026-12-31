using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;
using LuMemo.Core.Storage;

namespace LuMemo.Cli;

/// <summary>
/// Local JSON CLI engine for Lu-memo reusing LuMemo.Core directly (zero UI dependency).
/// Designed for automation scripts and authorized local AI Agents.
/// </summary>
public static class CliRunner
{
    public const string Version = "0.3.2";

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Execute(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? workspaceOverride = null;
        string sourceTag = "cli";
        bool compact = false;
        var positional = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--workspace" or "-w" when i + 1 < args.Length:
                    workspaceOverride = args[++i];
                    break;
                case "--source" when i + 1 < args.Length:
                    sourceTag = args[++i];
                    break;
                case "--compact":
                    compact = true;
                    break;
                case "--drafts" or "--draft" or "--overdue" or "--archived" or "--clear":
                    options[a[2..]] = "true";
                    break;
                case "--version" or "-v":
                    WriteOk(stdout, compact, "version", null, new { version = Version });
                    return 0;
                case "--help" or "-h":
                    WriteHelp(stdout, compact);
                    return 0;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal))
                    {
                        string key = a[2..];
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                            options[key] = args[++i];
                        else
                            options[key] = "true";
                    }
                    else
                    {
                        positional.Add(a);
                    }
                    break;
            }
        }

        if (positional.Count == 0 || positional[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            WriteHelp(stdout, compact);
            return 0;
        }

        string command = positional[0].ToLowerInvariant();
        string workspacePath = ResolveWorkspacePath(workspaceOverride);

        try
        {
            using var store = new WorkspaceStore(workspacePath);
            return command switch
            {
                "projects" => RunProjects(store, stdout, compact),
                "list" => RunList(store, options, stdout, compact),
                "search" => RunSearch(store, positional, options, stdout, compact),
                "show" => RunShow(store, positional, stdout, compact),
                "create" => RunCreate(store, options, sourceTag, stdout, compact),
                "append" => RunAppend(store, positional, options, sourceTag, stdout, compact),
                "status" => RunStatus(store, positional, options, sourceTag, stdout, compact),
                "move" => RunMove(store, positional, options, sourceTag, stdout, compact),
                "remind" => RunRemind(store, positional, options, sourceTag, stdout, compact),
                "archive" => RunArchive(store, positional, stdout, compact),
                "unarchive" => RunUnarchive(store, positional, stdout, compact),
                "snapshot" => RunSnapshot(store, positional, options, stdout, compact),
                "snapshots" => RunSnapshotsList(store, positional, stdout, compact),
                "restore-snapshot" => RunRestoreSnapshot(store, positional, stdout, compact),
                _ => WriteError(stdout, compact, $"Unknown command '{command}'. Run 'lumemo help' for available commands.", 1)
            };
        }
        catch (Exception ex)
        {
            stderr.WriteLine(ex.Message);
            return WriteError(stdout, compact, ex.Message, 1);
        }
    }

    private static int RunProjects(WorkspaceStore store, TextWriter stdout, bool compact)
    {
        var activeNotes = store.LoadAllActiveNotes();
        var groups = new List<object>
        {
            new
            {
                id = (string?)null,
                name = WorkspaceStore.DraftsFolderName,
                folder = WorkspaceStore.DraftsFolderName,
                directory = store.GetNotesDirectoryForProject(null),
                is_drafts = true,
                archived = false,
                note_count = activeNotes.Count(n => n.IsDraft)
            }
        };

        foreach (var p in store.Config.Projects.OrderBy(p => p.Order))
        {
            string folder = store.ResolveGroupFolderName(p.Id);
            groups.Add(new
            {
                id = (string?)p.Id,
                name = p.Name,
                folder,
                directory = Path.Combine(store.Paths.NotesDirectory, folder),
                is_drafts = false,
                archived = p.Archived,
                note_count = activeNotes.Count(n => string.Equals(n.Project, p.Id, StringComparison.OrdinalIgnoreCase))
            });
        }

        WriteOk(stdout, compact, "projects", store.Paths.RootDirectory, new { count = groups.Count, groups });
        return 0;
    }

    private static int RunMove(WorkspaceStore store, List<string> pos, Dictionary<string, string?> opts, string sourceTag, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo move <note-id> [--project <id> | --draft]", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        bool toDraft = opts.ContainsKey("draft") || opts.ContainsKey("drafts");
        string? targetProj = opts.GetValueOrDefault("project");
        if (!toDraft && string.IsNullOrWhiteSpace(targetProj))
            return WriteError(stdout, compact, "Specify --project <id> or --draft.", 1);

        doc.Project = toDraft ? null : targetProj!.Trim();
        doc.Source = sourceTag;
        var outcome = store.SaveNote(doc);
        if (outcome.Kind == SaveOutcomeKind.ConflictFrozen)
            return WriteError(stdout, compact, outcome.Message ?? "Conflict detected.", 2);

        WriteOk(stdout, compact, "move", store.Paths.RootDirectory, ToSummaryDto(store, outcome.Document));
        return 0;
    }

    private static int RunList(WorkspaceStore store, Dictionary<string, string?> opts, TextWriter stdout, bool compact)
    {
        bool archived = opts.ContainsKey("archived");
        IEnumerable<NoteDocument> seq = archived ? store.LoadArchivedNotes() : store.LoadAllActiveNotes();

        if (opts.ContainsKey("drafts"))
            seq = seq.Where(n => n.IsDraft);
        else if (opts.TryGetValue("project", out var proj) && !string.IsNullOrWhiteSpace(proj))
            seq = seq.Where(n => string.Equals(n.Project, proj, StringComparison.OrdinalIgnoreCase));

        if (opts.TryGetValue("status", out var status) && !string.IsNullOrWhiteSpace(status))
            seq = seq.Where(n => string.Equals(n.StatusKey, status, StringComparison.OrdinalIgnoreCase));

        if (opts.ContainsKey("overdue"))
        {
            var now = DateTimeOffset.Now;
            seq = seq.Where(n => n.RemindAt.HasValue && n.RemindAt.Value <= now);
        }

        var items = seq.Select(n => ToSummaryDto(store, n)).ToList();
        WriteOk(stdout, compact, "list", store.Paths.RootDirectory, new { count = items.Count, notes = items });
        return 0;
    }

    private static int RunSearch(WorkspaceStore store, List<string> pos, Dictionary<string, string?> opts, TextWriter stdout, bool compact)
    {
        string query = pos.Count > 1 ? string.Join(" ", pos.Skip(1)) : (opts.GetValueOrDefault("query") ?? "");
        string? filter = opts.GetValueOrDefault("filter");
        var matches = store.Search(store.LoadAllActiveNotes(), query, filter);
        var items = matches.Select(n => ToSummaryDto(store, n)).ToList();
        WriteOk(stdout, compact, "search", store.Paths.RootDirectory, new { query, filter, count = items.Count, notes = items });
        return 0;
    }

    private static int RunShow(WorkspaceStore store, List<string> pos, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo show <note-id>", 1);

        var note = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1])
                   ?? FindNoteByIdOrPrefix(store.LoadArchivedNotes(), pos[1]);
        if (note == null)
            return WriteError(stdout, compact, $"Note not found: {pos[1]}", 1);

        WriteOk(stdout, compact, "show", store.Paths.RootDirectory, ToDetailDto(store, note));
        return 0;
    }

    private static int RunCreate(WorkspaceStore store, Dictionary<string, string?> opts, string sourceTag, TextWriter stdout, bool compact)
    {
        string? title = opts.GetValueOrDefault("title");
        if (string.IsNullOrWhiteSpace(title))
            return WriteError(stdout, compact, "Usage: lumemo create --title <title> [--project <id>] [--status <key>] [--body <text>]", 1);

        string? projectId = opts.GetValueOrDefault("project");
        var doc = store.CreateNote(title, projectId, withCheckpointSkeleton: false);
        doc.Source = sourceTag;

        if (opts.TryGetValue("status", out var status) && !string.IsNullOrWhiteSpace(status))
            doc.StatusKey = status;
        if (opts.TryGetValue("next", out var next) && !string.IsNullOrWhiteSpace(next))
            doc.NextAction = next;
        if (opts.TryGetValue("blocked", out var blocked) && !string.IsNullOrWhiteSpace(blocked))
            doc.BlockedBy = blocked;
        if (opts.TryGetValue("assignee", out var assignee) && !string.IsNullOrWhiteSpace(assignee))
            doc.Assignee = assignee;
        if (opts.TryGetValue("body", out var body) && body != null)
            doc.Body = body.Replace("\\n", "\n", StringComparison.Ordinal);

        var outcome = store.SaveNote(doc);
        WriteOk(stdout, compact, "create", store.Paths.RootDirectory, ToDetailDto(store, outcome.Document));
        return 0;
    }

    private static int RunAppend(WorkspaceStore store, List<string> pos, Dictionary<string, string?> opts, string sourceTag, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo append <note-id> [--text <line>] [--todo <item>]", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        string? text = opts.GetValueOrDefault("text");
        string? todo = opts.GetValueOrDefault("todo");
        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(todo))
            return WriteError(stdout, compact, "Provide at least one of --text or --todo.", 1);

        var structured = StructuredBodyCodec.Parse(doc.Body);
        if (!string.IsNullOrWhiteSpace(todo))
            structured.Todos.Add(new EditableTodoItem { IsCompleted = false, Text = todo.Trim() });

        if (!string.IsNullOrWhiteSpace(text))
        {
            string cleanLine = text.Replace("\\n", "\n", StringComparison.Ordinal).Trim();
            if (structured.Todos.Count > 0 || structured.Table != null)
            {
                structured.TrailingProseMarkdown = string.IsNullOrWhiteSpace(structured.TrailingProseMarkdown)
                    ? cleanLine
                    : $"{structured.TrailingProseMarkdown}\n{cleanLine}";
            }
            else
            {
                structured.ProseMarkdown = string.IsNullOrWhiteSpace(structured.ProseMarkdown)
                    ? cleanLine
                    : $"{structured.ProseMarkdown}\n{cleanLine}";
            }
        }

        doc.Body = StructuredBodyCodec.Serialize(structured, doc.LineEnding);
        doc.Source = sourceTag;
        var outcome = store.SaveNote(doc);
        if (outcome.Kind == SaveOutcomeKind.ConflictFrozen)
            return WriteError(stdout, compact, outcome.Message ?? "Conflict detected.", 2);

        WriteOk(stdout, compact, "append", store.Paths.RootDirectory, ToDetailDto(store, outcome.Document));
        return 0;
    }

    private static int RunStatus(WorkspaceStore store, List<string> pos, Dictionary<string, string?> opts, string sourceTag, TextWriter stdout, bool compact)
    {
        if (pos.Count < 3)
            return WriteError(stdout, compact, "Usage: lumemo status <note-id> <status-key> [--next <text>] [--blocked <text>] [--assignee <name>]", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        doc.StatusKey = pos[2];
        if (opts.TryGetValue("next", out var next))
            doc.NextAction = string.IsNullOrWhiteSpace(next) ? null : next;
        if (opts.TryGetValue("blocked", out var blocked))
            doc.BlockedBy = string.IsNullOrWhiteSpace(blocked) ? null : blocked;
        if (opts.TryGetValue("assignee", out var assignee))
            doc.Assignee = string.IsNullOrWhiteSpace(assignee) ? null : assignee;

        doc.Source = sourceTag;
        var outcome = store.SaveNote(doc);
        if (outcome.Kind == SaveOutcomeKind.ConflictFrozen)
            return WriteError(stdout, compact, outcome.Message ?? "Conflict detected.", 2);

        WriteOk(stdout, compact, "status", store.Paths.RootDirectory, ToSummaryDto(store, outcome.Document));
        return 0;
    }

    private static int RunRemind(WorkspaceStore store, List<string> pos, Dictionary<string, string?> opts, string sourceTag, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo remind <note-id> [--at <iso|15m|1h|24h>] [--repeat daily|weekdays|weekly] [--note <text>] [--clear]", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        if (opts.ContainsKey("clear"))
        {
            doc.RemindAt = null;
            doc.RemindRepeat = null;
            doc.RemindNote = null;
        }
        else
        {
            string? atRaw = opts.GetValueOrDefault("at");
            if (string.IsNullOrWhiteSpace(atRaw))
                return WriteError(stdout, compact, "Specify --at <iso|15m|1h|24h> or --clear.", 1);

            if (!TryParseReminderTime(atRaw, out var remindAt))
                return WriteError(stdout, compact, $"Invalid --at value '{atRaw}'. Expected ISO 8601 or 15m / 1h / 24h.", 1);

            doc.RemindAt = remindAt;
            if (opts.TryGetValue("repeat", out var rep))
                doc.RemindRepeat = ReminderRepeatCodec.Parse(rep).ToWireValue();
            if (opts.TryGetValue("note", out var note))
                doc.RemindNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        }

        doc.Source = sourceTag;
        var outcome = store.SaveNote(doc);
        WriteOk(stdout, compact, "remind", store.Paths.RootDirectory, ToSummaryDto(store, outcome.Document));
        return 0;
    }

    private static int RunArchive(WorkspaceStore store, List<string> pos, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo archive <note-id>", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        store.ArchiveNote(doc);
        WriteOk(stdout, compact, "archive", store.Paths.RootDirectory, new { id = doc.Id, archived_path = doc.FilePath });
        return 0;
    }

    private static int RunUnarchive(WorkspaceStore store, List<string> pos, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo unarchive <note-id>", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadArchivedNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Archived note not found: {pos[1]}", 1);

        var restored = store.UnarchiveNote(doc);
        if (restored == null)
            return WriteError(stdout, compact, "Failed to unarchive note.", 1);

        WriteOk(stdout, compact, "unarchive", store.Paths.RootDirectory, ToSummaryDto(store, restored));
        return 0;
    }

    private static int RunSnapshot(WorkspaceStore store, List<string> pos, Dictionary<string, string?> opts, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo snapshot <note-id> [--label <name>]", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        var snap = store.CreateSnapshot(doc, opts.GetValueOrDefault("label"));
        WriteOk(stdout, compact, "snapshot", store.Paths.RootDirectory, new
        {
            note_id = doc.Id,
            file_name = snap.FileName,
            label = snap.Label,
            created_at = snap.CreatedAt,
            size_bytes = snap.SizeBytes
        });
        return 0;
    }

    private static int RunSnapshotsList(WorkspaceStore store, List<string> pos, TextWriter stdout, bool compact)
    {
        if (pos.Count < 2)
            return WriteError(stdout, compact, "Usage: lumemo snapshots <note-id>", 1);

        var snaps = store.ListSnapshots(pos[1]);
        WriteOk(stdout, compact, "snapshots", store.Paths.RootDirectory, new
        {
            note_id = pos[1],
            count = snaps.Count,
            snapshots = snaps.Select(s => new
            {
                file_name = s.FileName,
                label = s.Label,
                created_at = s.CreatedAt,
                size_bytes = s.SizeBytes
            })
        });
        return 0;
    }

    private static int RunRestoreSnapshot(WorkspaceStore store, List<string> pos, TextWriter stdout, bool compact)
    {
        if (pos.Count < 3)
            return WriteError(stdout, compact, "Usage: lumemo restore-snapshot <note-id> <snapshot-file>", 1);

        var doc = FindNoteByIdOrPrefix(store.LoadAllActiveNotes(), pos[1]);
        if (doc == null)
            return WriteError(stdout, compact, $"Active note not found: {pos[1]}", 1);

        var snaps = store.ListSnapshots(doc.Id);
        var match = snaps.FirstOrDefault(s =>
            s.FileName.Equals(pos[2], StringComparison.OrdinalIgnoreCase)
            || s.FileName.StartsWith(pos[2], StringComparison.OrdinalIgnoreCase));
        if (match == null)
            return WriteError(stdout, compact, $"Snapshot not found: {pos[2]}", 1);

        var restored = store.RestoreSnapshot(doc, match.FullPath);
        WriteOk(stdout, compact, "restore-snapshot", store.Paths.RootDirectory, ToDetailDto(store, restored));
        return 0;
    }

    private static bool TryParseReminderTime(string raw, out DateTimeOffset result)
    {
        var now = DateTimeOffset.Now;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "15m": result = now.AddMinutes(15); return true;
            case "1h": result = now.AddHours(1); return true;
            case "24h": result = now.AddHours(24); return true;
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out result);
    }

    private static NoteDocument? FindNoteByIdOrPrefix(IEnumerable<NoteDocument> notes, string idOrPrefix)
    {
        var list = notes.ToList();
        var exact = list.FirstOrDefault(n => n.Id.Equals(idOrPrefix, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
            return exact;

        var prefixMatches = list.Where(n => n.Id.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        return prefixMatches.Count == 1 ? prefixMatches[0] : null;
    }

    private static object ToSummaryDto(WorkspaceStore store, NoteDocument n)
    {
        var st = NoteStatusCodec.Resolve(n.StatusKey, store.Config.CustomStatuses);
        var todos = n.ExtractTodos();
        return new
        {
            id = n.Id,
            title = n.Title,
            project = n.Project,
            folder = store.ResolveGroupFolderName(n.Project),
            is_draft = n.IsDraft,
            status = n.StatusKey,
            status_label = st.DisplayName,
            assignee = n.Assignee,
            next_action = n.NextAction,
            blocked_by = n.BlockedBy,
            remind_at = n.RemindAt,
            remind_repeat = n.RemindRepeat,
            remind_note = n.RemindNote,
            overdue = n.RemindAt.HasValue && n.RemindAt.Value <= DateTimeOffset.Now,
            todos_open = todos.Count(t => !t.IsCompleted),
            todos_done = todos.Count(t => t.IsCompleted),
            updated_at = n.UpdatedAt,
            source = n.Source,
            file_path = n.FilePath
        };
    }

    private static object ToDetailDto(WorkspaceStore store, NoteDocument n)
    {
        var st = NoteStatusCodec.Resolve(n.StatusKey, store.Config.CustomStatuses);
        var structured = StructuredBodyCodec.Parse(n.Body);
        return new
        {
            id = n.Id,
            title = n.Title,
            project = n.Project,
            folder = store.ResolveGroupFolderName(n.Project),
            is_draft = n.IsDraft,
            status = n.StatusKey,
            status_label = st.DisplayName,
            assignee = n.Assignee,
            next_action = n.NextAction,
            blocked_by = n.BlockedBy,
            remind_at = n.RemindAt,
            remind_repeat = n.RemindRepeat,
            remind_note = n.RemindNote,
            updated_at = n.UpdatedAt,
            source = n.Source,
            file_path = n.FilePath,
            prose = structured.ProseMarkdown,
            trailing_prose = structured.TrailingProseMarkdown,
            todos = structured.Todos.Select(t => new { completed = t.IsCompleted, text = t.Text, completed_date = t.CompletedDate }),
            table = structured.Table?.Rows,
            images = structured.Images.Select(i => new { label = i.Label, path = i.RelativePath }),
            body = n.Body
        };
    }

    private static string ResolveWorkspacePath(string? cliOverride)
    {
        if (WorkspaceBootstrap.TryResolveExistingWorkspace(cliOverride, out string resolved, out _))
            return resolved;

        return WorkspaceBootstrap.GetDefaultCustomWorkspacePath();
    }

    private static void WriteHelp(TextWriter stdout, bool compact)
    {
        WriteOk(stdout, compact, "help", null, new
        {
            version = Version,
            usage = "lumemo <command> [args] [--workspace <dir>] [--source <tag>] [--compact]",
            commands = new[]
            {
                "projects",
                "list [--project <id>] [--drafts] [--status <key>] [--overdue] [--archived]",
                "search <query> [--filter actionable|waiting|review|drafts]",
                "show <id>",
                "create --title <title> [--project <id>] [--status <key>] [--next <text>] [--blocked <text>] [--assignee <name>] [--body <text>]",
                "append <id> [--text <line>] [--todo <item>]",
                "status <id> <status-key> [--next <text>] [--blocked <text>] [--assignee <name>]",
                "move <id> [--project <id> | --draft]",
                "remind <id> [--at <iso|15m|1h|24h>] [--repeat daily|weekdays|weekly] [--note <text>] [--clear]",
                "archive <id>",
                "unarchive <id>",
                "snapshot <id> [--label <name>]",
                "snapshots <id>",
                "restore-snapshot <id> <snapshot-file>"
            }
        });
    }

    private static void WriteOk(TextWriter stdout, bool compact, string command, string? workspace, object data)
    {
        var payload = new { ok = true, command, workspace, data };
        stdout.WriteLine(JsonSerializer.Serialize(payload, compact ? CompactJson : PrettyJson));
    }

    private static int WriteError(TextWriter stdout, bool compact, string message, int exitCode)
    {
        var payload = new { ok = false, error = message };
        stdout.WriteLine(JsonSerializer.Serialize(payload, compact ? CompactJson : PrettyJson));
        return exitCode;
    }
}
