using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using LuMemo.App.Capture;
using LuMemo.App.Shell;
using LuMemo.App.Views;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;
using LuMemo.Core.Storage;
using Microsoft.Win32;
using WpfApplication = System.Windows.Application;

namespace LuMemo.App.Services;

/// <summary>
/// Orchestrates workspace persistence, Drawer+Pin sticky note windows,
/// EdgeDockWindow, OverviewWindow, reminders, theme, session layout restore,
/// global hotkeys, and continuous screenshot capture.
/// </summary>
public sealed class WorkspaceController : IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly GlobalHotkeyManager _hotkeys;
    private readonly TrayManager _tray;
    private readonly Action? _releaseSingleInstanceForRestart;
    private readonly ReminderScheduler _reminderScheduler = new();
    private readonly DispatcherTimer _reminderTimer;
    private readonly DispatcherTimer _layoutSaveDebounceTimer;
    private readonly List<NoteDocument> _notes = [];
    private readonly Dictionary<string, StickyNoteWindow> _openWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PinnedImageWindow> _pinnedImages = [];
    private readonly Dictionary<string, ReminderToastWindow> _activeToasts = new(StringComparer.OrdinalIgnoreCase);

    private EdgeDockWindow? _dockWindow;
    private OverviewWindow? _overviewWindow;
    private StickyNoteWindow? _activeDrawerWindow;
    private string? _lastFocusedNoteId;
    private bool _isCapturing;
    private bool _isShuttingDown;
    private bool _powerModeHooked;

    public WorkspaceController(
        string workspacePath,
        bool createStarterNotes = true,
        Action? releaseSingleInstanceForRestart = null)
    {
        _releaseSingleInstanceForRestart = releaseSingleInstanceForRestart;
        _store = new WorkspaceStore(workspacePath);
        ThemeManager.Apply(_store.Config.Theme);

        if (createStarterNotes)
            EnsureStarterNotesIfEmpty();

        _notes.AddRange(_store.LoadAllActiveNotes());
        _store.ExternalFileChanged += OnExternalFileChanged;
        _store.ExternalFileDeleted += OnExternalFileDeleted;
        _store.StartWatching();

        _reminderTimer = new DispatcherTimer();
        _reminderTimer.Tick += (_, _) =>
        {
            _reminderTimer.Stop();
            CheckAndDispatchDueReminders();
        };

        _layoutSaveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _layoutSaveDebounceTimer.Tick += (_, _) =>
        {
            _layoutSaveDebounceTimer.Stop();
            if (!_isShuttingDown)
                _store.SaveConfig();
        };

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _powerModeHooked = true;

        _hotkeys = new GlobalHotkeyManager();
        _tray = new TrayManager(
            onOpenOverview: ToggleOverview,
            onToggleDock: ToggleDockVisibility,
            onQuickDraft: () => CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false),
            onContinuousCapture: () => StartContinuousCapture(targetNoteId: null),
            onOpenManager: () => OpenWorkspaceManager(0),
            onOpenSettings: OpenSettingsWindow,
            onOpenWorkspaceFolder: OpenWorkspaceInExplorer,
            onExit: ExitApplication,
            hotkeyLabelsProvider: () => (
                Config.Hotkeys.ToggleDock,
                Config.Hotkeys.QuickDraft,
                Config.Hotkeys.ToggleOverview,
                Config.Hotkeys.CaptureScreenshot));
    }

    public WorkspaceStore Store => _store;
    public WorkspaceConfig Config => _store.Config;
    public IReadOnlyList<NoteDocument> Notes => _notes;
    public IReadOnlyList<string> CurrentHotkeyConflicts => _hotkeys.Conflicts;

    public void StartUi(bool openInitialNote = true)
    {
        _dockWindow = new EdgeDockWindow(this);
        _dockWindow.Show();

        RegisterHotkeys();

        if (openInitialNote && _notes.Count > 0)
        {
            int restoredPinned = 0;
            foreach (var pinnedId in Config.PinnedNoteIds.ToList())
            {
                if (FindNote(pinnedId) != null)
                {
                    OpenNote(pinnedId, asPinned: true, activate: false);
                    restoredPinned++;
                }
            }

            if (restoredPinned == 0)
            {
                var initial = _notes.FirstOrDefault(n => n.Id == Config.LastActiveNoteId) ?? _notes[0];
                OpenNote(initial.Id, asPinned: false, activate: true);
            }
        }

        // Defer non-first-frame work (reminder catch-up + expired recovery pruning) until ApplicationIdle
        WpfApplication.Current.Dispatcher.BeginInvoke(() =>
        {
            CheckAndDispatchDueReminders();
            _ = Task.Run(() =>
            {
                try { _store.PruneExpiredRecoveryFiles(); } catch { }
            });
        }, DispatcherPriority.ApplicationIdle);
    }

    public void RegisterHotkeys()
    {
        _hotkeys.UnregisterAll();
        var hk = Config.Hotkeys;
        _hotkeys.TryRegister(hk.ToggleDock, ToggleDockVisibility);
        _hotkeys.TryRegister(hk.QuickDraft, () => CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false));
        _hotkeys.TryRegister(hk.ToggleOverview, ToggleOverview);
        _hotkeys.TryRegister(hk.CaptureScreenshot, () => StartContinuousCapture(targetNoteId: null));
    }

    /// <summary>
    /// Updates global hotkeys at runtime and returns any conflicting hotkey gestures that failed OS registration.
    /// </summary>
    public IReadOnlyList<string> UpdateHotkeys(HotkeyConfig updatedHotkeys)
    {
        Config.Hotkeys = updatedHotkeys;
        _store.SaveConfig();
        RegisterHotkeys();
        return _hotkeys.Conflicts.ToList();
    }

    public void ApplyDockSettingsChanged()
    {
        _store.SaveConfig();
        _dockWindow?.UpdateHoverConfig();
        RefreshDockAndOverview();
    }

    public NoteDocument? FindNote(string id) => _notes.FirstOrDefault(n => n.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<NoteDocument> GetNotesForGroup(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return _notes.Where(n => n.IsDraft).OrderByDescending(n => n.UpdatedAt).ToList();

        return _notes.Where(n => string.Equals(n.Project, projectId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => n.UpdatedAt)
            .ToList();
    }

    public void OpenGroup(string? projectId)
    {
        var groupNotes = GetNotesForGroup(projectId);
        if (groupNotes.Count > 0)
            OpenNote(groupNotes[0].Id, asPinned: false);
        else
            CreateAndOpenNote(projectId, withCheckpointSkeleton: false);
    }

    public NoteDocument CreateAndOpenNote(string? projectId, bool withCheckpointSkeleton = false)
    {
        string defaultTitle = string.IsNullOrWhiteSpace(projectId) ? "快速草稿" : "新建便笺";
        var created = _store.CreateNote(defaultTitle, projectId, withCheckpointSkeleton);
        _notes.Insert(0, created);
        RefreshDockAndOverview();
        OpenNote(created.Id, asPinned: false);
        return created;
    }

    public void OpenNote(string noteId, bool? asPinned = null, bool activate = true, NoteWindowLayout? sourceLayout = null)
    {
        var doc = FindNote(noteId);
        if (doc == null)
            return;

        doc.HasExternalUpdate = false;
        _lastFocusedNoteId = doc.Id;
        Config.LastActiveNoteId = doc.Id;
        ScheduleConfigSave();

        if (_openWindows.TryGetValue(doc.Id, out var existing))
        {
            if (existing.IsFolded)
                existing.SetFolded(false);
            if (sourceLayout != null && !existing.IsPinned)
                existing.ApplyInheritedSize(sourceLayout.Width, sourceLayout.Height);
            existing.Show();
            if (activate)
                existing.Activate();
            RefreshDockAndOverview();
            return;
        }

        bool startPinned = asPinned ?? Config.PinnedNoteIds.Contains(doc.Id, StringComparer.OrdinalIgnoreCase);

        // Capture current drawer size & position BEFORE closing so switching notes stays rock-steady
        NoteWindowLayout? previousDrawerLayout = null;
        if (!startPinned && _activeDrawerWindow != null && !_activeDrawerWindow.IsPinned)
        {
            previousDrawerLayout = _activeDrawerWindow.CaptureLayoutState();
            var toClose = _activeDrawerWindow;
            _activeDrawerWindow = null;
            toClose.FlushAndClose();
        }

        var inherited = sourceLayout ?? previousDrawerLayout;
        NoteWindowLayout? targetLayout = null;
        if (Config.WindowLayouts.TryGetValue(doc.Id, out var savedLayout))
        {
            targetLayout = new NoteWindowLayout
            {
                Left = savedLayout.Left,
                Top = savedLayout.Top,
                Width = savedLayout.Width,
                Height = savedLayout.Height,
                IsFolded = savedLayout.IsFolded,
                GalleryHeight = savedLayout.GalleryHeight,
                ImageZoom = savedLayout.ImageZoom,
                IsImagesCollapsed = savedLayout.IsImagesCollapsed
            };

            if (inherited != null && !startPinned)
            {
                targetLayout.Width = inherited.Width;
                targetLayout.Height = inherited.Height;
                targetLayout.IsFolded = false;
                if (previousDrawerLayout != null && previousDrawerLayout.Left.HasValue && previousDrawerLayout.Top.HasValue)
                {
                    targetLayout.Left = previousDrawerLayout.Left;
                    targetLayout.Top = previousDrawerLayout.Top;
                }
            }
        }
        else if (inherited != null && !startPinned)
        {
            targetLayout = new NoteWindowLayout
            {
                Left = previousDrawerLayout?.Left,
                Top = previousDrawerLayout?.Top,
                Width = inherited.Width,
                Height = inherited.Height,
                IsFolded = false
            };
        }

        var win = new StickyNoteWindow(this, doc, startPinned: startPinned, initialLayout: targetLayout);
        if (targetLayout != null)
        {
            win.ApplySavedLayout(targetLayout);
            if (!targetLayout.Left.HasValue || !targetLayout.Top.HasValue)
                PositionNewNoteWindow(win);
        }
        else
        {
            PositionNewNoteWindow(win);
        }

        _openWindows[doc.Id] = win;
        if (!win.IsPinned)
            _activeDrawerWindow = win;
        else
            SyncPinnedIdsInConfig();

        win.Closed += (_, _) =>
        {
            Config.WindowLayouts[doc.Id] = win.CaptureLayoutState();
            _openWindows.Remove(doc.Id);
            if (ReferenceEquals(_activeDrawerWindow, win))
                _activeDrawerWindow = null;

            if (!_isShuttingDown)
            {
                SyncPinnedIdsInConfig();
                ScheduleConfigSave();
                RefreshDockAndOverview();
            }
        };

        win.Show();
        if (activate)
            win.Activate();
        RefreshDockAndOverview();
    }

    public void OnNotePinChanged(StickyNoteWindow win, bool pinned)
    {
        if (pinned && ReferenceEquals(_activeDrawerWindow, win))
        {
            _activeDrawerWindow = null;
        }
        else if (!pinned)
        {
            if (_activeDrawerWindow != null && !ReferenceEquals(_activeDrawerWindow, win) && !_activeDrawerWindow.IsPinned)
                _activeDrawerWindow.FlushAndClose();
            _activeDrawerWindow = win;
        }

        SyncPinnedIdsInConfig();
        ScheduleConfigSave();
    }

    public void SaveNoteWindowLayout(string noteId, NoteWindowLayout layout)
    {
        if (_isShuttingDown)
            return;
        Config.WindowLayouts[noteId] = layout;
        ScheduleConfigSave();
    }

    private void SyncPinnedIdsInConfig()
    {
        Config.PinnedNoteIds = _openWindows
            .Where(kv => kv.Value.IsPinned)
            .Select(kv => kv.Key)
            .ToList();
    }

    private void ScheduleConfigSave()
    {
        _layoutSaveDebounceTimer.Stop();
        _layoutSaveDebounceTimer.Start();
    }

    public SaveOutcome SaveNote(NoteDocument doc)
    {
        string previousFilePath = doc.FilePath;
        var outcome = _store.SaveNote(doc);
        if (outcome.Kind == SaveOutcomeKind.MergedAndSaved)
            ReplaceNoteReference(doc.Id, outcome.Document);

        if (!string.IsNullOrWhiteSpace(previousFilePath)
            && !string.IsNullOrWhiteSpace(outcome.Document.FilePath)
            && !string.Equals(previousFilePath, outcome.Document.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            RemapPinnedImagesForNoteMove(previousFilePath, outcome.Document.FilePath);
        }

        RefreshDockAndOverview();
        ScheduleNextReminderCheck();
        return outcome;
    }

    public NoteDocument UpdateStatusKeyQuick(string noteId, string statusKey)
    {
        var doc = FindNote(noteId) ?? throw new InvalidOperationException("Note not found");
        doc.StatusKey = statusKey;
        var outcome = SaveNote(doc);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.ReloadFromDocument(outcome.Document);
        return outcome.Document;
    }

    #region Reminders (Zero-Polling Scheduler + Sleep/Wake Catch-up + Non-Focus-Stealing Toast)

    public void SetNoteReminder(NoteDocument doc, DateTimeOffset? remindAt, string? repeatWire, string? remindNote = null)
    {
        doc.RemindAt = remindAt;
        doc.RemindRepeat = remindAt.HasValue ? repeatWire : null;
        doc.RemindNote = remindAt.HasValue && !string.IsNullOrWhiteSpace(remindNote) ? remindNote.Trim() : null;
        _reminderScheduler.ClearFiredState(doc.Id);
        CloseReminderToast(doc.Id);

        var outcome = SaveNote(doc);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.ReloadFromDocument(outcome.Document);

        CheckAndDispatchDueReminders();
    }

    public void SnoozeNoteReminder(string noteId, SnoozePreset preset)
    {
        var doc = FindNote(noteId);
        if (doc == null)
            return;

        _reminderScheduler.Snooze(doc, preset, DateTimeOffset.Now);
        CloseReminderToast(noteId);

        var outcome = SaveNote(doc);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.ReloadFromDocument(outcome.Document);

        ScheduleNextReminderCheck();
    }

    public void AcknowledgeNoteReminder(string noteId)
    {
        var doc = FindNote(noteId);
        if (doc == null)
            return;

        _reminderScheduler.AcknowledgeOrAdvance(doc, DateTimeOffset.Now);
        CloseReminderToast(noteId);

        var outcome = SaveNote(doc);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.ReloadFromDocument(outcome.Document);

        ScheduleNextReminderCheck();
    }

    private void CheckAndDispatchDueReminders()
    {
        if (_isShuttingDown)
            return;

        var now = DateTimeOffset.Now;
        var dueNotes = _reminderScheduler.EvaluateDueReminders(_notes, now);
        if (dueNotes.Count > 0)
        {
            foreach (var due in dueNotes)
                ShowReminderToast(due);
            RefreshDockAndOverview();
        }

        ScheduleNextReminderCheck();
    }

    private void ScheduleNextReminderCheck()
    {
        _reminderTimer.Stop();
        if (_isShuttingDown)
            return;

        var wait = _reminderScheduler.ComputeNextWaitInterval(
            _notes,
            DateTimeOffset.Now,
            maxInterval: TimeSpan.FromMinutes(30));

        if (!wait.HasValue)
            return;

        _reminderTimer.Interval = wait.Value < TimeSpan.FromMilliseconds(250)
            ? TimeSpan.FromMilliseconds(250)
            : wait.Value;
        _reminderTimer.Start();
    }

    private void ShowReminderToast(NoteDocument doc)
    {
        CloseReminderToast(doc.Id);

        int stackIndex = _activeToasts.Count;
        var toast = new ReminderToastWindow(
            doc,
            stackIndex,
            onOpen: id => OpenNote(id),
            onSnooze: SnoozeNoteReminder,
            onAcknowledge: AcknowledgeNoteReminder);

        _activeToasts[doc.Id] = toast;
        toast.Closed += (_, _) =>
        {
            _activeToasts.Remove(doc.Id);
            RepositionActiveToasts();
        };
        toast.Show();
    }

    private void CloseReminderToast(string noteId)
    {
        if (_activeToasts.TryGetValue(noteId, out var existing))
        {
            _activeToasts.Remove(noteId);
            existing.Close();
        }
    }

    private void RepositionActiveToasts()
    {
        int i = 0;
        foreach (var toast in _activeToasts.Values)
            toast.PositionBottomRight(i++);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && !_isShuttingDown)
        {
            WpfApplication.Current?.Dispatcher.BeginInvoke(() =>
            {
                CheckAndDispatchDueReminders();
                RefreshDockAndOverview();
            });
        }
    }

    #endregion

    #region Custom Statuses, Projects, Archive, Recovery, Export & Settings

    public CustomStatusConfig AddCustomStatus(string name, string colorHex)
    {
        string trimmed = name.Trim();
        var existing = Config.CustomStatuses.FirstOrDefault(c =>
            string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Color = colorHex;
            _store.SaveConfig();
            RefreshAllStatusVisuals();
            return existing;
        }

        var created = new CustomStatusConfig
        {
            Id = trimmed,
            Name = trimmed,
            Color = colorHex
        };
        Config.CustomStatuses.Add(created);
        _store.SaveConfig();
        RefreshAllStatusVisuals();
        return created;
    }

    public void DeleteCustomStatus(string statusId)
    {
        Config.CustomStatuses.RemoveAll(c => string.Equals(c.Id, statusId, StringComparison.OrdinalIgnoreCase));
        _store.SaveConfig();
        RefreshAllStatusVisuals();
    }

    public ProjectConfig AddProject(string name, string colorHex)
    {
        string trimmed = name.Trim();
        string baseId = GenerateProjectId(trimmed);
        string uniqueId = baseId;
        int n = 1;
        while (Config.Projects.Any(p => p.Id.Equals(uniqueId, StringComparison.OrdinalIgnoreCase)))
            uniqueId = $"{baseId}-{n++}";

        int maxOrder = Config.Projects.Count > 0 ? Config.Projects.Max(p => p.Order) : 0;
        var created = new ProjectConfig
        {
            Id = uniqueId,
            Name = trimmed,
            Color = colorHex,
            Order = maxOrder + 1,
            Archived = false
        };
        Config.Projects.Add(created);
        _store.SaveConfig();
        RefreshAllVisualsAfterProjectChange();
        return created;
    }

    public void RenameProject(ProjectConfig project, string newName)
    {
        string oldFolderDir = Path.Combine(_store.Paths.NotesDirectory, _store.ResolveGroupFolderName(project.Id));
        var movedMap = _store.RenameProjectDirectory(project, newName);
        string newFolderDir = Path.Combine(_store.Paths.NotesDirectory, _store.ResolveGroupFolderName(project.Id));

        var relocatedNoteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (movedMap.Count > 0)
        {
            foreach (var note in _notes)
            {
                if (movedMap.TryGetValue(note.FilePath, out var newPath))
                {
                    note.FilePath = newPath;
                    relocatedNoteIds.Add(note.Id);
                }
            }
        }

        RemapPinnedImagesForDirectoryMove(oldFolderDir, newFolderDir);
        RefreshAllVisualsAfterProjectChange(relocatedNoteIds);
    }

    public void DeleteProject(ProjectConfig project)
    {
        string oldFolderDir = Path.Combine(_store.Paths.NotesDirectory, _store.ResolveGroupFolderName(project.Id));
        string draftsDir = _store.GetNotesDirectoryForProject(null);
        var movedMap = _store.DeleteProject(project);

        var relocatedNoteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var note in _notes)
        {
            if (string.Equals(note.Project, project.Id, StringComparison.OrdinalIgnoreCase))
            {
                note.Project = null;
                if (movedMap.TryGetValue(note.FilePath, out var newPath))
                {
                    note.FilePath = newPath;
                    relocatedNoteIds.Add(note.Id);
                }
            }
        }

        RemapPinnedImagesForDirectoryMove(oldFolderDir, draftsDir);
        RefreshAllVisualsAfterProjectChange(relocatedNoteIds);
    }

    public void RefreshAllVisualsAfterProjectChange(ISet<string>? relocatedNoteIds = null)
    {
        foreach (var (noteId, win) in _openWindows)
        {
            var latest = FindNote(noteId);
            if (latest != null && relocatedNoteIds != null && relocatedNoteIds.Contains(noteId))
                win.RefreshAfterFilePathRelocated(latest.FilePath, latest.Project);
            else
                win.RefreshProjectPill();
        }
        RefreshDockAndOverview();
    }

    private void RemapPinnedImagesForNoteMove(string oldNotePath, string newNotePath)
    {
        string? oldDir = Path.GetDirectoryName(Path.GetFullPath(oldNotePath));
        string? newDir = Path.GetDirectoryName(Path.GetFullPath(newNotePath));
        if (!string.IsNullOrEmpty(oldDir) && !string.IsNullOrEmpty(newDir))
            RemapPinnedImagesForDirectoryMove(oldDir, newDir);
    }

    private void RemapPinnedImagesForDirectoryMove(string oldNoteDir, string newNoteDir)
    {
        if (_pinnedImages.Count == 0)
            return;

        string oldAssetsPrefix = Path.GetFullPath(Path.Combine(oldNoteDir, "assets"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string newAssetsDir = Path.GetFullPath(Path.Combine(newNoteDir, "assets"));

        if (string.Equals(oldAssetsPrefix.TrimEnd(Path.DirectorySeparatorChar), newAssetsDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var pinWin in _pinnedImages)
        {
            string fullPin = Path.GetFullPath(pinWin.ImageFullPath);
            if (!fullPin.StartsWith(oldAssetsPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string relUnderAssets = fullPin[oldAssetsPrefix.Length..];
            string candidateNew = Path.Combine(newAssetsDir, relUnderAssets);
            if (File.Exists(candidateNew))
                pinWin.RemapImagePath(candidateNew);
        }
    }

    public void ArchiveNote(NoteDocument doc)
    {
        CloseReminderToast(doc.Id);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.FlushAndClose();

        _store.ArchiveNote(doc);
        _notes.RemoveAll(n => n.Id.Equals(doc.Id, StringComparison.OrdinalIgnoreCase));
        Config.PinnedNoteIds.RemoveAll(id => id.Equals(doc.Id, StringComparison.OrdinalIgnoreCase));
        _store.SaveConfig();
        RefreshDockAndOverview();
        ScheduleNextReminderCheck();
    }

    public NoteDocument? UnarchiveNote(NoteDocument archivedDoc)
    {
        var restored = _store.UnarchiveNote(archivedDoc);
        if (restored == null)
            return null;

        _notes.RemoveAll(n => n.Id.Equals(restored.Id, StringComparison.OrdinalIgnoreCase));
        _notes.Insert(0, restored);
        RefreshDockAndOverview();
        ScheduleNextReminderCheck();
        return restored;
    }

    public NoteDocument? RestoreNoteFromRecovery(string recoveryFilePath)
    {
        var restored = _store.RestoreDeletedNoteFromRecovery(recoveryFilePath);
        if (restored == null)
            return null;

        _notes.RemoveAll(n => n.Id.Equals(restored.Id, StringComparison.OrdinalIgnoreCase));
        _notes.Insert(0, restored);
        RefreshDockAndOverview();
        ScheduleNextReminderCheck();
        return restored;
    }

    public void ExportSingleNoteInteractive(NoteDocument doc, Window? owner = null)
    {
        var dlg = new SaveFileDialog
        {
            Title = $"导出单篇便笺 — {doc.Title}",
            Filter = "便携便笺包 (*.zip)|*.zip",
            FileName = $"{doc.Id}-export.zip"
        };
        if (dlg.ShowDialog(owner) != true)
            return;

        try
        {
            int assetCount = _store.ExportSingleNotePackage(doc, dlg.FileName);
            MessageBox.Show(
                $"已导出「{doc.Title}」及 {assetCount} 张关联图片至：\n{dlg.FileName}",
                "导出完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败：{ex.Message}", "Lu-memo", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public NoteSnapshotInfo SaveNoteSnapshot(NoteDocument doc, string? label = null) =>
        _store.CreateSnapshot(doc, label);

    public NoteDocument RestoreNoteSnapshot(NoteDocument doc, string snapshotFullPath)
    {
        var restored = _store.RestoreSnapshot(doc, snapshotFullPath);
        ReplaceNoteReference(doc.Id, restored);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.ReloadFromDocument(restored);
        RefreshDockAndOverview();
        ScheduleNextReminderCheck();
        return restored;
    }

    public void OpenSettingsWindow()
    {
        var dlg = new SettingsWindow(this);
        dlg.ShowDialog();
    }

    public void OpenWorkspaceManager(int initialTab = 0)
    {
        var dlg = new WorkspaceManagerWindow(this, initialTab);
        dlg.ShowDialog();
    }

    private void RefreshAllStatusVisuals()
    {
        foreach (var win in _openWindows.Values)
            win.RefreshStatusPill();
        RefreshDockAndOverview();
    }

    private static string GenerateProjectId(string name)
    {
        var chars = name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray();
        if (chars.Length >= 2)
            return new string(chars[..Math.Min(chars.Length, 16)]);
        return $"proj-{DateTime.Now:HHmmss}";
    }

    #endregion

    public void StartContinuousCapture(string? targetNoteId)
    {
        if (_isCapturing)
            return;
        _isCapturing = true;

        var hiddenWindows = new List<(Window Win, EventHandler ClosedHandler)>();
        var closedDuringCapture = new HashSet<Window>();

        void TrackAndHide(Window w)
        {
            EventHandler handler = (_, _) => closedDuringCapture.Add(w);
            w.Closed += handler;
            hiddenWindows.Add((w, handler));
            w.Hide();
        }

        void RestoreHiddenWindows()
        {
            foreach (var (w, handler) in hiddenWindows)
            {
                w.Closed -= handler;
                if (!closedDuringCapture.Contains(w))
                {
                    try { w.Show(); } catch (InvalidOperationException) { }
                }
            }
            hiddenWindows.Clear();
        }

        try
        {
            var target = !string.IsNullOrWhiteSpace(targetNoteId)
                ? FindNote(targetNoteId)
                : (_lastFocusedNoteId != null ? FindNote(_lastFocusedNoteId) : _notes.FirstOrDefault());

            target ??= CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);

            if (_dockWindow is { IsVisible: true }) TrackAndHide(_dockWindow);
            if (_overviewWindow is { IsVisible: true }) TrackAndHide(_overviewWindow);
            foreach (var w in _openWindows.Values.Where(w => w.IsVisible).ToList())
                TrackAndHide(w);

            WpfApplication.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            Thread.Sleep(90);

            var overlay = new ScreenCaptureOverlay(pngBytes =>
            {
                // Save directly into target note's group assets/ folder (notes/<group>/assets/)
                string relPath = _store.SaveImageBytes(pngBytes, target.Project);
                WpfApplication.Current.Dispatcher.Invoke(() =>
                {
                    var latest = FindNote(target.Id) ?? target;
                    AppendImageToNote(latest, relPath);
                });
                return relPath;
            });

            overlay.ShowDialog();

            RestoreHiddenWindows();

            if (overlay.CapturedCount > 0)
            {
                var freshTarget = FindNote(target.Id) ?? target;
                OpenNote(freshTarget.Id);
                if (_openWindows.TryGetValue(freshTarget.Id, out var win))
                    win.RevealImagesAfterCapture(freshTarget);
            }
        }
        finally
        {
            RestoreHiddenWindows();
            _isCapturing = false;
        }
    }

    public string SaveClipboardOrDroppedImage(NoteDocument doc, byte[] pngBytes)
    {
        string relPath = _store.SaveImageBytes(pngBytes, doc.Project);
        AppendImageToNote(doc, relPath);
        return relPath;
    }

    public void ToggleOverview()
    {
        if (_overviewWindow != null && _overviewWindow.IsVisible)
        {
            _overviewWindow.Hide();
            return;
        }

        if (_overviewWindow == null)
        {
            _overviewWindow = new OverviewWindow(this);
            _overviewWindow.Closed += (_, _) => _overviewWindow = null;
        }

        _overviewWindow.PositionNearDock(_dockWindow);
        _overviewWindow.Show();
        _overviewWindow.EnsureFresh();
        _overviewWindow.Activate();
        _overviewWindow.FocusSearchBox();
    }

    public void ToggleDockVisibility()
    {
        if (_dockWindow == null)
            return;

        if (_dockWindow.IsVisible)
            _dockWindow.Hide();
        else
            _dockWindow.ShowWithoutStealingFocus();
    }

    /// <summary>
    /// Invoked when the user launches a second LuMemo.exe while already running:
    /// brings the edge dock and active sticky note (or overview) smoothly to the front.
    /// </summary>
    public void BringToFrontFromSecondInstance()
    {
        if (_isShuttingDown)
            return;

        _dockWindow?.ShowWithoutStealingFocus();

        StickyNoteWindow? targetWin = null;
        if (_lastFocusedNoteId != null && _openWindows.TryGetValue(_lastFocusedNoteId, out var lastOpen))
            targetWin = lastOpen;
        else if (_activeDrawerWindow != null)
            targetWin = _activeDrawerWindow;
        else
            targetWin = _openWindows.Values.FirstOrDefault();

        if (targetWin != null)
        {
            if (targetWin.IsFolded)
                targetWin.SetFolded(false);
            targetWin.Show();
            targetWin.Activate();
            return;
        }

        if (_notes.Count > 0)
        {
            var initial = _notes.FirstOrDefault(n => n.Id == Config.LastActiveNoteId) ?? _notes[0];
            OpenNote(initial.Id, activate: true);
        }
        else
        {
            ToggleOverview();
        }
    }

    public void SwitchWorkspaceAndRestart(string newWorkspaceDir, bool isPortable = false)
    {
        string fullNew = Path.GetFullPath(newWorkspaceDir);
        bool effectivePortable = isPortable || WorkspaceBootstrap.IsPortableWorkspacePath(fullNew);
        WorkspaceBootstrap.SaveSelection(fullNew, effectivePortable);
        if (StartupRegistration.IsEnabled())
            StartupRegistration.SetEnabled(true, effectivePortable ? null : fullNew);

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        FlushAllStateBeforeExit();
        _releaseSingleInstanceForRestart?.Invoke();

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = effectivePortable ? "" : $"--workspace \"{fullNew}\"",
                UseShellExecute = true
            });
        }
        catch { }

        WpfApplication.Current.Shutdown();
    }

    public void OpenWorkspaceInExplorer()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = _store.Paths.RootDirectory,
            UseShellExecute = true
        });
    }

    public void RefreshDockAndOverview()
    {
        _dockWindow?.RefreshTabs();
        _overviewWindow?.MarkDirtyOrRefresh();
    }

    public void DeleteNoteToRecovery(NoteDocument doc)
    {
        CloseReminderToast(doc.Id);
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.CloseWithoutSaving();
        _store.DeleteNoteToRecovery(doc);
        _notes.RemoveAll(n => n.Id == doc.Id);
        Config.PinnedNoteIds.RemoveAll(id => id.Equals(doc.Id, StringComparison.OrdinalIgnoreCase));
        _store.SaveConfig();
        RefreshDockAndOverview();
        ScheduleNextReminderCheck();
    }

    public void PinImageToScreen(string fullPath, string label, double initialWidth, double initialHeight, Point? spawnTopLeft = null)
    {
        var win = new PinnedImageWindow(fullPath, label, initialWidth, initialHeight, spawnTopLeft, onImageSaved: OnPinnedImageSaved);
        _pinnedImages.Add(win);
        win.Closed += (_, _) => _pinnedImages.Remove(win);
        win.Show();
    }

    private void OnPinnedImageSaved(string fullPath)
    {
        foreach (var noteWin in _openWindows.Values)
            noteWin.RefreshImageAsset(fullPath);

        foreach (var pinWin in _pinnedImages)
        {
            if (string.Equals(pinWin.ImageFullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                pinWin.ReloadImageFromDisk();
        }
    }

    public void ExitApplication()
    {
        if (!FlushAllStateBeforeExit())
            return;

        WpfApplication.Current.Shutdown();
    }

    private bool FlushAllStateBeforeExit()
    {
        if (_isShuttingDown)
            return false;
        _isShuttingDown = true;

        _reminderTimer.Stop();
        _layoutSaveDebounceTimer.Stop();

        // Snapshot exact pinned set & window layouts BEFORE closing windows
        SyncPinnedIdsInConfig();
        foreach (var (id, win) in _openWindows)
            Config.WindowLayouts[id] = win.CaptureLayoutState();

        foreach (var toast in _activeToasts.Values.ToList())
            toast.Close();
        _activeToasts.Clear();

        foreach (var pin in _pinnedImages.ToList())
            pin.Close();
        foreach (var win in _openWindows.Values.ToList())
            win.FlushAndClose();

        _store.SaveConfig();
        Dispose();
        return true;
    }

    private void AppendImageToNote(NoteDocument doc, string relativeAssetPath)
    {
        var structured = StructuredBodyCodec.Parse(doc.Body);
        string label = $"图{structured.Images.Count + 1}";
        structured.Images.Add(new GalleryImageItem { Label = label, RelativePath = relativeAssetPath });

        doc.Body = StructuredBodyCodec.Serialize(structured, doc.LineEnding);
        SaveNote(doc);
    }

    private void OnExternalFileChanged(object? sender, string fullPath)
    {
        WpfApplication.Current.Dispatcher.BeginInvoke(() =>
        {
            var fresh = _store.LoadNote(fullPath);
            if (fresh == null)
                return;

            var existing = _notes.FirstOrDefault(n =>
                string.Equals(n.FilePath, fullPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.Id, fresh.Id, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {
                fresh.HasExternalUpdate = true;
                _notes.Insert(0, fresh);
                RefreshDockAndOverview();
                CheckAndDispatchDueReminders();
                return;
            }

            if (string.Equals(existing.BaseSha256, fresh.BaseSha256, StringComparison.Ordinal))
                return;

            bool becameWaitingReview = existing.Status != NoteStatus.WaitingReview && fresh.Status == NoteStatus.WaitingReview;

            if (_openWindows.TryGetValue(existing.Id, out var openWin))
            {
                openWin.HandleExternalUpdate(fresh);
            }
            else
            {
                fresh.HasExternalUpdate = true;
                ReplaceNoteReference(existing.Id, fresh);
            }

            if (becameWaitingReview && Config.NotifyOnWaitingReview)
                _tray.ShowBalloon("Lu-memo · 待人工审核", $"「{fresh.Title}」已被外部更新为待人工审核。");

            RefreshDockAndOverview();
            CheckAndDispatchDueReminders();
        });
    }

    private void OnExternalFileDeleted(object? sender, string fullPath)
    {
        WpfApplication.Current.Dispatcher.BeginInvoke(() =>
        {
            var existing = _notes.FirstOrDefault(n => string.Equals(n.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                return;

            CloseReminderToast(existing.Id);
            if (_openWindows.TryGetValue(existing.Id, out var win))
                win.CloseWithoutSaving();
            _notes.Remove(existing);
            RefreshDockAndOverview();
            ScheduleNextReminderCheck();
        });
    }

    private void ReplaceNoteReference(string id, NoteDocument replacement)
    {
        int idx = _notes.FindIndex(n => n.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            _notes[idx] = replacement;
        else
            _notes.Insert(0, replacement);
    }

    private void PositionNewNoteWindow(StickyNoteWindow win)
    {
        var workArea = _dockWindow?.CurrentMonitorWorkAreaDip ?? SystemParameters.WorkArea;
        int offset = (_openWindows.Count % 4) * 28;
        double rightEdge = _dockWindow != null && Config.Dock.Edge == "right"
            ? _dockWindow.Left - 14
            : workArea.Right - 96;

        win.Left = Math.Max(workArea.Left + 24, rightEdge - win.Width - offset);
        win.Top = Math.Max(workArea.Top + 36, workArea.Top + 72 + offset);
    }

    private void EnsureStarterNotesIfEmpty()
    {
        if (Directory.EnumerateFiles(_store.Paths.NotesDirectory, "*.md", SearchOption.AllDirectories).Any())
            return;

        var welcome = _store.CreateNote("欢迎使用 Lu-memo", projectId: null, withCheckpointSkeleton: false);
        welcome.Status = NoteStatus.InProgress;
        welcome.Body = "随手记一条自由草稿，点击上方工具栏可随时调整字号/颜色、添加 **○ 待办**、**⊞ 表格** 或按 `Ctrl+Alt+A` **内置截图与标注**。\n\n- [ ] 试试双击标题重命名，或点右上角 `—` 折叠为状态胶囊\n- [ ] 点击右上角「草稿 ▾ → 管理项目」按需创建自己的分组目录\n- [ ] 右键屏幕边缘收纳条或托盘图标，可切换主题、快捷键与工作区目录";
        _store.SaveNote(welcome, updateTimestamp: false);
    }

    public void Dispose()
    {
        if (_powerModeHooked)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _powerModeHooked = false;
        }
        ThemeManager.Cleanup();
        _reminderTimer.Stop();
        _layoutSaveDebounceTimer.Stop();
        _hotkeys.Dispose();
        _tray.Dispose();
        _store.Dispose();
    }
}
