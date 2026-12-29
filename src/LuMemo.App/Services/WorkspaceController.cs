using System.Diagnostics;
using System.IO;
using System.Windows;
using LuMemo.App.Capture;
using LuMemo.App.Shell;
using LuMemo.App.Views;
using LuMemo.App.Win32;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Storage;
using WpfApplication = System.Windows.Application;

namespace LuMemo.App.Services;

/// <summary>
/// Orchestrates workspace persistence, Drawer+Pin sticky note windows,
/// EdgeDockWindow, OverviewWindow, global hotkeys, and continuous screenshot capture.
/// </summary>
public sealed class WorkspaceController : IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly GlobalHotkeyManager _hotkeys;
    private readonly TrayManager _tray;
    private readonly List<NoteDocument> _notes = [];
    private readonly Dictionary<string, StickyNoteWindow> _openWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PinnedImageWindow> _pinnedImages = [];

    private EdgeDockWindow? _dockWindow;
    private OverviewWindow? _overviewWindow;
    private StickyNoteWindow? _activeDrawerWindow;
    private string? _lastFocusedNoteId;
    private bool _isCapturing;
    private bool _isShuttingDown;

    public WorkspaceController(string workspacePath)
    {
        _store = new WorkspaceStore(workspacePath);
        EnsureStarterNotesIfEmpty();

        _notes.AddRange(_store.LoadAllActiveNotes());
        _store.ExternalFileChanged += OnExternalFileChanged;
        _store.ExternalFileDeleted += OnExternalFileDeleted;
        _store.StartWatching();

        _hotkeys = new GlobalHotkeyManager();
        _tray = new TrayManager(
            onOpenOverview: ToggleOverview,
            onToggleDock: ToggleDockVisibility,
            onQuickDraft: () => CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false),
            onContinuousCapture: () => StartContinuousCapture(targetNoteId: null),
            onOpenWorkspaceFolder: OpenWorkspaceInExplorer,
            onExit: ExitApplication);
    }

    public WorkspaceStore Store => _store;
    public WorkspaceConfig Config => _store.Config;
    public IReadOnlyList<NoteDocument> Notes => _notes;

    public void StartUi(bool openInitialNote = true)
    {
        _dockWindow = new EdgeDockWindow(this);
        _dockWindow.Show();

        RegisterHotkeys();

        if (openInitialNote && _notes.Count > 0)
        {
            var initial = _notes.FirstOrDefault(n => n.Id == Config.LastActiveNoteId) ?? _notes[0];
            OpenNote(initial.Id, asPinned: false);
        }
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
    /// Reserved customization interface for updating global hotkeys at runtime.
    /// Returns any conflicting hotkey gestures that failed OS registration.
    /// </summary>
    public IReadOnlyList<string> UpdateHotkeys(HotkeyConfig updatedHotkeys)
    {
        Config.Hotkeys = updatedHotkeys;
        _store.SaveConfig();
        RegisterHotkeys();
        return _hotkeys.Conflicts.ToList();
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
        {
            OpenNote(groupNotes[0].Id, asPinned: false);
        }
        else
        {
            CreateAndOpenNote(projectId, withCheckpointSkeleton: !string.IsNullOrWhiteSpace(projectId));
        }
    }

    public NoteDocument CreateAndOpenNote(string? projectId, bool withCheckpointSkeleton)
    {
        string defaultTitle = string.IsNullOrWhiteSpace(projectId) ? "快速草稿" : "新工作断点";
        var created = _store.CreateNote(defaultTitle, projectId, withCheckpointSkeleton);
        _notes.Insert(0, created);
        RefreshDockAndOverview();
        OpenNote(created.Id, asPinned: false);
        return created;
    }

    public void OpenNote(string noteId, bool? asPinned = null)
    {
        var doc = FindNote(noteId);
        if (doc == null)
            return;

        doc.HasExternalUpdate = false;
        _lastFocusedNoteId = doc.Id;
        Config.LastActiveNoteId = doc.Id;
        _store.SaveConfig();

        if (_openWindows.TryGetValue(doc.Id, out var existing))
        {
            if (existing.IsFolded)
                existing.SetFolded(false);
            existing.Show();
            existing.Activate();
            RefreshDockAndOverview();
            return;
        }

        // Drawer + Pin discipline: close previous unpinned drawer note when opening another
        if (_activeDrawerWindow != null && !_activeDrawerWindow.IsPinned)
        {
            var toClose = _activeDrawerWindow;
            _activeDrawerWindow = null;
            toClose.FlushAndClose();
        }

        var win = new StickyNoteWindow(this, doc, startPinned: asPinned ?? false);
        PositionNewNoteWindow(win);
        _openWindows[doc.Id] = win;
        if (!win.IsPinned)
            _activeDrawerWindow = win;

        win.Closed += (_, _) =>
        {
            _openWindows.Remove(doc.Id);
            if (ReferenceEquals(_activeDrawerWindow, win))
                _activeDrawerWindow = null;
            RefreshDockAndOverview();
        };

        win.Show();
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
    }

    public SaveOutcome SaveNote(NoteDocument doc)
    {
        var outcome = _store.SaveNote(doc);
        if (outcome.Kind == SaveOutcomeKind.MergedAndSaved)
        {
            ReplaceNoteReference(doc.Id, outcome.Document);
        }
        RefreshDockAndOverview();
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
            Id = trimmed, // Keep human-readable stable key for Markdown Front Matter & Agent clarity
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

    private void RefreshAllStatusVisuals()
    {
        foreach (var win in _openWindows.Values)
            win.RefreshStatusPill();
        RefreshDockAndOverview();
    }

    public void StartContinuousCapture(string? targetNoteId)
    {
        if (_isCapturing)
            return;
        _isCapturing = true;

        var hiddenWindows = new List<Window>();
        try
        {
            var target = !string.IsNullOrWhiteSpace(targetNoteId)
                ? FindNote(targetNoteId)
                : (_lastFocusedNoteId != null ? FindNote(_lastFocusedNoteId) : _notes.FirstOrDefault());

            target ??= CreateAndOpenNote(projectId: null, withCheckpointSkeleton: false);

            // Temporarily hide Lu-memo windows during desktop frame grab so they don't pollute the screenshot
            if (_dockWindow is { IsVisible: true }) { _dockWindow.Hide(); hiddenWindows.Add(_dockWindow); }
            if (_overviewWindow is { IsVisible: true }) { _overviewWindow.Hide(); hiddenWindows.Add(_overviewWindow); }
            foreach (var w in _openWindows.Values.Where(w => w.IsVisible))
            {
                w.Hide();
                hiddenWindows.Add(w);
            }

            // Brief yield so DWM finishes hiding windows before BitBlt
            WpfApplication.Current.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            Thread.Sleep(90);

            var overlay = new ScreenCaptureOverlay(pngBytes =>
            {
                string relPath = _store.SaveImageBytes(pngBytes);
                AppendImageToNote(target, relPath);
                return relPath;
            });

            overlay.ShowDialog();

            foreach (var w in hiddenWindows)
                w.Show();
            hiddenWindows.Clear();

            if (overlay.CapturedCount > 0)
            {
                OpenNote(target.Id);
                if (_openWindows.TryGetValue(target.Id, out var win))
                    win.RevealImagesAfterCapture(target);
            }
        }
        finally
        {
            foreach (var w in hiddenWindows)
                w.Show();
            _isCapturing = false;
        }
    }

    public string SaveClipboardOrDroppedImage(NoteDocument doc, byte[] pngBytes)
    {
        string relPath = _store.SaveImageBytes(pngBytes);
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

        _overviewWindow.RefreshList();
        _overviewWindow.PositionNearDock(_dockWindow);
        _overviewWindow.Show();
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
        if (_overviewWindow is { IsVisible: true })
            _overviewWindow.RefreshList();
    }

    public void DeleteNoteToRecovery(NoteDocument doc)
    {
        if (_openWindows.TryGetValue(doc.Id, out var win))
            win.CloseWithoutSaving();
        _store.DeleteNoteToRecovery(doc);
        _notes.RemoveAll(n => n.Id == doc.Id);
        RefreshDockAndOverview();
    }

    public void PinImageToScreen(string fullPath, string label, double initialWidth, double initialHeight, Point? spawnTopLeft = null)
    {
        var win = new PinnedImageWindow(fullPath, label, initialWidth, initialHeight, spawnTopLeft);
        _pinnedImages.Add(win);
        win.Closed += (_, _) => _pinnedImages.Remove(win);
        win.Show();
    }

    public void ExitApplication()
    {
        if (_isShuttingDown)
            return;
        _isShuttingDown = true;

        foreach (var pin in _pinnedImages.ToList())
            pin.Close();
        foreach (var win in _openWindows.Values.ToList())
            win.FlushAndClose();

        _store.SaveConfig();
        Dispose();
        WpfApplication.Current.Shutdown();
    }

    private void AppendImageToNote(NoteDocument doc, string relativeAssetPath)
    {
        // Place newly captured screenshots cleanly into the bottom image gallery ONLY
        // (do not spam prose text; user drags images into text whenever they want an inline 图N link).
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

            if (becameWaitingReview)
                _tray.ShowBalloon("Lu-memo · 待人工审核", $"「{fresh.Title}」已被外部更新为待人工审核。");

            RefreshDockAndOverview();
        });
    }

    private void OnExternalFileDeleted(object? sender, string fullPath)
    {
        WpfApplication.Current.Dispatcher.BeginInvoke(() =>
        {
            var existing = _notes.FirstOrDefault(n => string.Equals(n.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                return;

            if (_openWindows.TryGetValue(existing.Id, out var win))
                win.CloseWithoutSaving();
            _notes.Remove(existing);
            RefreshDockAndOverview();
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
        var workArea = SystemParameters.WorkArea;
        int offset = (_openWindows.Count % 4) * 28;
        double rightEdge = _dockWindow != null && Config.Dock.Edge == "right"
            ? _dockWindow.Left - 14
            : workArea.Right - 96;

        win.Left = Math.Max(workArea.Left + 24, rightEdge - win.Width - offset);
        win.Top = Math.Max(workArea.Top + 36, workArea.Top + 72 + offset);
    }

    private void EnsureStarterNotesIfEmpty()
    {
        if (Directory.EnumerateFiles(_store.Paths.NotesDirectory, "*.md").Any())
            return;

        // Seed 6 clean generic sample notes demonstrating Apple-Notes rich text, circular todos, and customizable table
        var n1 = _store.CreateNote("后端接口重构", "engineering", withCheckpointSkeleton: false);
        n1.Status = NoteStatus.WaitingReview;
        n1.NextAction = "确认字段兼容性后合并分支并运行回归测试";
        n1.BlockedBy = "等待接口变更评审意见";
        n1.RemindAt = DateTimeOffset.Now.AddDays(1).Date.AddHours(10);
        n1.Body = "已完成 **核心路由拆分** 与单元测试，构建全部通过。\n\n- [x] 整理新旧响应字段对照表 (2026-12-29)\n- [ ] 按评审意见微调分页参数\n- [ ] 执行全量回归验证\n\n| 事项 | 进度 | 备注 |\n| --- | --- | --- |\n| 路由拆分 | 已完成 | 构建通过 |\n| 兼容性评审 | 待审核 | 等待接口评审意见 |";
        _store.SaveNote(n1, updateTimestamp: false);

        var n2 = _store.CreateNote("模型推理延迟压测", "research", withCheckpointSkeleton: false);
        n2.Status = NoteStatus.WaitingQuota;
        n2.NextAction = "额度恢复后继续执行第 3 组批量基准对比";
        n2.BlockedBy = "计算额度恢复";
        n2.Body = "前两组实验数据已归档，恢复后直接补跑第 3 组。\n\n- [x] 整理基线脚本 (2026-12-28)\n- [ ] 补跑第 3 组吞吐测试";
        _store.SaveNote(n2, updateTimestamp: false);

        var n3 = _store.CreateNote("系统论文速记", "research", withCheckpointSkeleton: false);
        n3.Status = NoteStatus.InProgress;
        n3.NextAction = "复核第 4 节实验配置并记录对比表";
        n3.Body = "重点关注低内存数据结构与增量同步策略。\n\n- [x] 提炼问题定义 (2026-12-29)\n- [ ] 补充与现有方案的差异对比";
        _store.SaveNote(n3, updateTimestamp: false);

        var n4 = _store.CreateNote("同步回归脚本", "engineering", withCheckpointSkeleton: false);
        n4.Status = NoteStatus.WaitingAgent;
        n4.NextAction = "查看外部 Agent 产出的并发测试日志";
        n4.BlockedBy = "等待脚本运行完成";
        n4.Body = "可直接用任意文本编辑器或外部 Agent 修改底层文件，桌面端 1 秒内自动同步。\n\n| 检查项 | 状态 | 备注 |\n| --- | --- | --- |\n| 并发冲突阻塞 | 已验证 | 自动备份至 recovery/ |\n| 外部静默更新 | 进行中 | 等待 Agent 输出日志 |";
        _store.SaveNote(n4, updateTimestamp: false);

        var n5 = _store.CreateNote("季度里程碑材料", "operations", withCheckpointSkeleton: false);
        n5.Status = NoteStatus.Paused;
        n5.NextAction = "导出实测启动与内存基准数据表";
        n5.Body = "- [ ] 汇总首轮性能实测报告";
        _store.SaveNote(n5, updateTimestamp: false);

        var n6 = _store.CreateNote("临时排查思路", projectId: null, withCheckpointSkeleton: false);
        n6.Status = NoteStatus.InProgress;
        n6.Body = "随手记一条自由草稿，可直接调整字体大小、颜色、加粗，或点击上方「○ 待办」「⊞ 表格」「📷 截图」。\n\n- [x] 验证草稿区随手创建 (2026-12-29)\n- [ ] 试试双击标题重命名与空白处自由拖动";
        _store.SaveNote(n6, updateTimestamp: false);
    }

    public void Dispose()
    {
        _hotkeys.Dispose();
        _tray.Dispose();
        _store.Dispose();
    }
}
