using System.Text.Json.Serialization;

namespace LuMemo.Core.Models;

public sealed class WorkspaceConfig
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("workspace_name")]
    public string WorkspaceName { get; set; } = "Lu-memo Workspace";

    // A value records the desktop's one-time initialization choice. Legacy workspaces
    // and workspaces created by the CLI have no recorded choice.
    [JsonPropertyName("starter_note_requested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StarterNoteRequested { get; set; }

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "system";

    [JsonPropertyName("dock")]
    public DockConfig Dock { get; set; } = new();

    [JsonPropertyName("hotkeys")]
    public HotkeyConfig Hotkeys { get; set; } = new();

    [JsonPropertyName("recovery")]
    public RecoveryConfig Recovery { get; set; } = new();

    [JsonPropertyName("projects")]
    public List<ProjectConfig> Projects { get; set; } = [];

    [JsonPropertyName("custom_statuses")]
    public List<CustomStatusConfig> CustomStatuses { get; set; } = [];

    [JsonPropertyName("last_active_note_id")]
    public string? LastActiveNoteId { get; set; }

    [JsonPropertyName("pinned_note_ids")]
    public List<string> PinnedNoteIds { get; set; } = [];

    [JsonPropertyName("notify_on_waiting_review")]
    public bool NotifyOnWaitingReview { get; set; } = true;

    [JsonPropertyName("window_layouts")]
    public Dictionary<string, NoteWindowLayout> WindowLayouts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class NoteWindowLayout
{
    [JsonPropertyName("left")]
    public double? Left { get; set; }

    [JsonPropertyName("top")]
    public double? Top { get; set; }

    [JsonPropertyName("width")]
    public double Width { get; set; } = 476;

    [JsonPropertyName("height")]
    public double Height { get; set; } = 560;

    [JsonPropertyName("is_folded")]
    public bool IsFolded { get; set; }

    [JsonPropertyName("gallery_height")]
    public double GalleryHeight { get; set; } = 215;

    [JsonPropertyName("image_zoom")]
    public double ImageZoom { get; set; } = 185;

    [JsonPropertyName("is_images_collapsed")]
    public bool IsImagesCollapsed { get; set; }
}

public sealed class DockConfig
{
    [JsonPropertyName("edge")]
    public string Edge { get; set; } = "right";

    [JsonPropertyName("offset_ratio")]
    public double OffsetRatio { get; set; } = 0.5;

    [JsonPropertyName("draggable")]
    public bool Draggable { get; set; } = true;

    [JsonPropertyName("hover_preview")]
    public bool HoverPreview { get; set; } = false;

    [JsonPropertyName("hover_delay_ms")]
    public int HoverDelayMs { get; set; } = 300;

    [JsonPropertyName("steal_focus_on_hover")]
    public bool StealFocusOnHover { get; set; } = false;

    [JsonPropertyName("monitor_device")]
    public string? MonitorDevice { get; set; }
}

public sealed class HotkeyConfig
{
    [JsonPropertyName("toggle_dock")]
    public string ToggleDock { get; set; } = "Ctrl+Alt+Space";

    [JsonPropertyName("quick_draft")]
    public string QuickDraft { get; set; } = "Ctrl+Alt+N";

    [JsonPropertyName("toggle_overview")]
    public string ToggleOverview { get; set; } = "Ctrl+Alt+O";

    [JsonPropertyName("capture_screenshot")]
    public string CaptureScreenshot { get; set; } = "Ctrl+Alt+A";
}

public sealed class RecoveryConfig
{
    [JsonPropertyName("retention_days")]
    public int RetentionDays { get; set; } = 30;

    [JsonPropertyName("max_snapshots_per_note")]
    public int MaxSnapshotsPerNote { get; set; } = 20;
}

public sealed class ProjectConfig
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("color")]
    public string Color { get; set; } = "#2563EB";

    [JsonPropertyName("icon")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; set; }

    [JsonPropertyName("order")]
    public int Order { get; set; }

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }
}

public sealed class WorkspacePaths
{
    public WorkspacePaths(string rootDirectory)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        NotesDirectory = Path.Combine(RootDirectory, "notes");
        AssetsDirectory = Path.Combine(RootDirectory, "assets");
        ArchiveDirectory = Path.Combine(RootDirectory, "archive");
        RecoveryDirectory = Path.Combine(RootDirectory, "recovery");
        SnapshotsDirectory = Path.Combine(RecoveryDirectory, "snapshots");
        ConfigFilePath = Path.Combine(RootDirectory, "config.json");
    }

    public string RootDirectory { get; }
    public string NotesDirectory { get; }
    public string AssetsDirectory { get; }
    public string ArchiveDirectory { get; }
    public string RecoveryDirectory { get; }
    public string SnapshotsDirectory { get; }
    public string ConfigFilePath { get; }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(NotesDirectory);
        Directory.CreateDirectory(AssetsDirectory);
        Directory.CreateDirectory(ArchiveDirectory);
        Directory.CreateDirectory(RecoveryDirectory);
    }
}
