using System.IO.Compression;
using System.Text.Json;
using LuMemo.Cli;
using LuMemo.Core.Imaging;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;
using LuMemo.Core.Reminders;
using LuMemo.Core.Storage;
using Xunit;

namespace LuMemo.Tests;

public sealed class CoreEngineTests : IDisposable
{
    private readonly string _tempDir;

    public CoreEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumemo-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Desktop_InitializesWelcomeDraftOnlyOnce(bool portable, bool requested)
    {
        string root = portable ? WorkspaceBootstrap.GetPortableWorkspacePath(_tempDir) : Path.Combine(_tempDir, "custom");
        string settings = Path.Combine(_tempDir, "settings");
        WorkspaceBootstrap.SaveSelection(root, portable, _tempDir, settings);
        using (var first = new WorkspaceStore(root, createStarterNotes: requested))
        {
            Assert.True(Directory.Exists(Path.Combine(root, "notes", "草稿")));
            Assert.Empty(first.Config.Projects);
            Assert.Equal(requested ? 1 : 0, first.LoadAllActiveNotes().Count);
        }

        Assert.True(WorkspaceBootstrap.TryResolveExistingWorkspace(null, out var resolved, out var isPortable,
            envOverride: "", baseDir: _tempDir, bootstrapDirOverride: settings));
        Assert.Equal(portable, isPortable);
        using (var reopened = new WorkspaceStore(resolved, createStarterNotes: true))
        {
            Assert.Equal(requested, reopened.Config.StarterNoteRequested);
            if (requested)
            {
                var welcome = Assert.Single(reopened.LoadAllActiveNotes());
                Assert.True(welcome.IsDraft);
                Assert.Equal("欢迎使用 Lu-memo", welcome.Title);
                reopened.DeleteNoteToRecovery(welcome);
            }
            else
                Assert.Empty(reopened.LoadAllActiveNotes());
        }

        using var final = new WorkspaceStore(resolved, createStarterNotes: true);
        Assert.Empty(final.LoadAllActiveNotes());
    }

    [Fact]
    public void Desktop_DoesNotSeedAnImportedWorkspaceWithExistingNotes()
    {
        var path = Path.Combine(_tempDir, "notes", "草稿", "保留.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "已有草稿");
        using var store = new WorkspaceStore(_tempDir, createStarterNotes: true);
        Assert.Single(Directory.EnumerateFiles(store.Paths.NotesDirectory, "*.md", SearchOption.AllDirectories));
        Assert.Equal("已有草稿", File.ReadAllText(path));
    }

    [Fact]
    public void Desktop_LegacyEmptyWorkspaceKeepsProjectsAndStaysEmpty()
    {
        File.WriteAllText(Path.Combine(_tempDir, "config.json"),
            """{"projects":[{"id":"old","name":"旧分组","color":"#123456"}]}""");
        using var store = new WorkspaceStore(_tempDir, createStarterNotes: true);
        Assert.Empty(store.LoadAllActiveNotes());
        var project = Assert.Single(store.Config.Projects);
        Assert.Equal("旧分组", project.Name);
        Assert.Equal("#123456", project.Color);
        Assert.Null(project.Icon);
        Assert.Null(store.Config.StarterNoteRequested);
    }

    [Theory]
    [InlineData("👩🏽‍💻")]
    [InlineData("icon:flask")]
    public void ProjectIcon_RoundTripsAndCanBeCleared(string icon)
    {
        using (var store = new WorkspaceStore(_tempDir))
        {
            store.Config.Projects.Add(new ProjectConfig { Id = "test", Name = "项目", Icon = icon });
            store.SaveConfig();
            using var json = JsonDocument.Parse(File.ReadAllText(store.Paths.ConfigFilePath));
            Assert.Equal(icon, json.RootElement.GetProperty("projects")[0].GetProperty("icon").GetString());
        }
        using (var reopened = new WorkspaceStore(_tempDir))
        {
            var project = Assert.Single(reopened.Config.Projects);
            Assert.Equal(icon, project.Icon);
            project.Icon = null;
            reopened.SaveConfig();
        }
        using var cleared = new WorkspaceStore(_tempDir);
        Assert.Null(Assert.Single(cleared.Config.Projects).Icon);
    }

    [Fact]
    public void CaptureBackdrop_TintsBgrChannelsAndIgnoresUnusedAlpha()
    {
        byte[] pixels = [0, 0, 0, 0, 255, 255, 255, 255, 42, 23, 15, 17, 1, 2, 3, 4];
        CaptureBackdrop.DimOpaque(pixels.AsSpan(0, 12));
        Assert.Equal(new byte[] { 20, 11, 7, 255, 153, 144, 140, 255, 42, 23, 15, 255, 1, 2, 3, 4 }, pixels);
    }

    [Fact]
    public void FrontMatterCodec_PreservesUnknownFieldsAndComments()
    {
        const string original = """
---
schema_version: 1
id: sample-note
# custom agent comment
project: engineering
custom_agent_tag: "keep-me-intact"
title: 原标题
status: in_progress
assignee: null
updated_at: "2026-12-29T09:00:00+08:00"
next_action: "下一步测试"
blocked_by: null
remind_at: null
source: manual
extra_nested:
  key1: val1
  key2: val2
---

## 正文
保留原始内容。
""";

        var doc = FrontMatterCodec.Parse(original, Path.Combine(_tempDir, "sample-note.md"));
        doc.Status = NoteStatus.WaitingReview;
        doc.NextAction = "评审后合并";

        var serialized = FrontMatterCodec.Serialize(doc);

        Assert.Contains("# custom agent comment", serialized);
        Assert.Contains("custom_agent_tag: \"keep-me-intact\"", serialized);
        Assert.Contains("extra_nested:", serialized);
        Assert.Contains("  key2: val2", serialized);
        Assert.Contains("status: waiting_review", serialized);
        Assert.Contains("next_action: \"评审后合并\"", serialized);
        Assert.Contains("## 正文", serialized);
    }

    [Fact]
    public void TodoMarkdownHelper_TogglesInPlaceWithoutReordering()
    {
        const string body = "## 待办\n- [ ] 第一项\n- [ ] 第二项\n- [ ] 第三项";
        var todos = TodoMarkdownHelper.ExtractTodos(body);
        Assert.Equal(3, todos.Count);

        var updated = TodoMarkdownHelper.ToggleTodoInPlace(body, todos[1].LineIndex, true, new DateOnly(2026, 12, 29));
        var lines = updated.Split('\n');

        Assert.Equal("- [ ] 第一项", lines[1]);
        Assert.Equal("- [x] 第二项 (2026-12-29)", lines[2]);
        Assert.Equal("- [ ] 第三项", lines[3]);

        var uncheckedBody = TodoMarkdownHelper.ToggleTodoInPlace(updated, todos[1].LineIndex, false);
        Assert.Equal("- [ ] 第二项", uncheckedBody.Split('\n')[2]);
    }

    [Fact]
    public void WorkspaceStore_MergesNonOverlappingExternalFrontMatterAndLocalBody()
    {
        using var store = new WorkspaceStore(_tempDir);
        var doc = store.CreateNote("接口重构", "engineering");
        doc.Body = "初始正文";
        store.SaveNote(doc);

        // External Agent updates ONLY status on disk
        var diskDoc = store.LoadNote(doc.FilePath)!;
        diskDoc.Status = NoteStatus.WaitingReview;
        diskDoc.Source = "agent:local";
        File.WriteAllText(doc.FilePath, FrontMatterCodec.Serialize(diskDoc));

        // User edits ONLY body in memory
        doc.Body = "初始正文\n用户新增一行记录";
        var outcome = store.SaveNote(doc);

        Assert.Equal(SaveOutcomeKind.MergedAndSaved, outcome.Kind);
        Assert.Equal(NoteStatus.WaitingReview, outcome.Document.Status);
        Assert.Contains("用户新增一行记录", outcome.Document.Body);
    }

    [Fact]
    public void WorkspaceStore_FreezesAutoSaveOnTrueBodyCollisionAndBacksUpOnResolve()
    {
        using var store = new WorkspaceStore(_tempDir);
        var doc = store.CreateNote("冲突测试", null); // Draft note (project: null)
        Assert.True(doc.IsDraft);
        doc.Body = "基线版本";
        store.SaveNote(doc);

        // External editor changes body
        var diskDoc = store.LoadNote(doc.FilePath)!;
        diskDoc.Body = "外部编辑器改写的正文";
        File.WriteAllText(doc.FilePath, FrontMatterCodec.Serialize(diskDoc));

        // Local user also changes body
        doc.Body = "用户本地改写的正文";
        var outcome = store.SaveNote(doc);

        Assert.Equal(SaveOutcomeKind.ConflictFrozen, outcome.Kind);
        Assert.True(doc.IsConflictFrozen);
        // Disk must NOT be overwritten while frozen
        Assert.Contains("外部编辑器改写的正文", File.ReadAllText(doc.FilePath));

        // Resolve by keeping local -> external copy backed up to recovery/
        store.ResolveConflictKeepLocal(doc);
        Assert.False(doc.IsConflictFrozen);
        Assert.Contains("用户本地改写的正文", File.ReadAllText(doc.FilePath));
        Assert.NotEmpty(Directory.GetFiles(store.Paths.RecoveryDirectory, "*conflict-external*.md"));
    }

    [Fact]
    public void WorkspaceStore_ScaleTest_100Notes1000TodosSearchAndOrphanCleanup()
    {
        using var store = new WorkspaceStore(_tempDir);
        for (int i = 0; i < 100; i++)
        {
            var note = store.CreateNote($"Task {i:D3}", i % 4 == 0 ? null : "engineering");
            note.NextAction = i == 57 ? "特殊验收关键字" : $"推进步骤 {i}";
            note.Body = string.Join("\n", Enumerable.Range(1, 10).Select(t => $"- [ ] Todo {i}-{t}"));
            store.SaveNote(note, updateTimestamp: false);
        }

        var loaded = store.LoadAllActiveNotes();
        Assert.Equal(100, loaded.Count);
        Assert.Equal(1000, loaded.Sum(n => n.ExtractTodos().Count));

        var matches = store.Search(loaded, "特殊验收关键字");
        Assert.Single(matches);
        Assert.Equal("Task 057", matches[0].Title);

        // Save an orphan asset into Drafts assets/ and verify cleanup moves it to recovery/
        var rel = store.SaveImageBytes([137, 80, 78, 71, 13, 10, 26, 10], projectId: null);
        Assert.StartsWith("./assets/", rel);
        int cleaned = store.CleanupUnreferencedAssetsToRecovery();
        Assert.Equal(1, cleaned);
        Assert.NotEmpty(Directory.GetFiles(store.Paths.RecoveryDirectory, "orphan-*"));
    }

    [Fact]
    public void StructuredBodyCodec_RoundTripsRichTextTodosTableAndCleanImageGallery()
    {
        const string markdown = """
今天完成 **核心重构**，参考 [图1](../assets/20261229-a1.png)。

- [x] 核对兼容性 (2026-12-29)
- [ ] 补跑回归用例

| 事项 | 进度 | 备注 |
| --- | --- | --- |
| 接口拆分 | 已完成 | 待审核 |
| 压测脚本 | 进行中 | 明早出数 |

---
![图1](../assets/20261229-a1.png)
![图2](../assets/20261229-b2.png)
""";

        var parsed = StructuredBodyCodec.Parse(markdown);

        Assert.Contains("**核心重构**", parsed.ProseMarkdown);
        Assert.DoesNotContain("![图1]", parsed.ProseMarkdown);
        Assert.Equal(2, parsed.Todos.Count);
        Assert.True(parsed.Todos[0].IsCompleted);
        Assert.Equal("2026-12-29", parsed.Todos[0].CompletedDate);
        Assert.NotNull(parsed.Table);
        Assert.Equal(3, parsed.Table!.Rows.Count);
        Assert.Equal("待审核", parsed.Table.Rows[1][2]);
        Assert.Equal(2, parsed.Images.Count);
        Assert.Equal("图1", parsed.Images[0].Label);
        Assert.Equal("图2", parsed.Images[1].Label);

        var serialized = StructuredBodyCodec.Serialize(parsed);
        var reparsed = StructuredBodyCodec.Parse(serialized);
        Assert.Equal(parsed.Todos.Count, reparsed.Todos.Count);
        Assert.Equal(parsed.Table.Rows.Count, reparsed.Table!.Rows.Count);
        Assert.Equal(parsed.Images.Count, reparsed.Images.Count);
    }

    [Fact]
    public void CustomStatus_PreservesWireKeyAndResolvesCustomColorPalette()
    {
        using var store = new WorkspaceStore(_tempDir);
        store.Config.CustomStatuses.Add(new CustomStatusConfig { Id = "urgent-exp", Name = "紧急实验", Color = "#E11D48" });
        store.SaveConfig();

        var doc = store.CreateNote("压测排期", "research");
        doc.StatusKey = "urgent-exp";
        store.SaveNote(doc);

        var reloaded = store.LoadNote(doc.FilePath)!;
        Assert.Equal("urgent-exp", reloaded.StatusKey);

        var resolved = NoteStatusCodec.Resolve(reloaded.StatusKey, store.Config.CustomStatuses);
        Assert.False(resolved.IsBuiltIn);
        Assert.Equal("紧急实验", resolved.DisplayName);
        Assert.Equal("#E11D48", resolved.DotHex);
    }

    [Fact]
    public void StructuredBodyCodec_NormalizesGappedFigureNumbersOnParse()
    {
        const string markdown = """
实验对比 [图2](../assets/a2.png) 与 [图3](../assets/a3.png)

---
![图2](../assets/a2.png)
![图3](../assets/a3.png)
""";

        var parsed = StructuredBodyCodec.Parse(markdown);
        Assert.Equal(2, parsed.Images.Count);
        Assert.Equal("图1", parsed.Images[0].Label);
        Assert.Equal("图2", parsed.Images[1].Label);
        Assert.Contains("[图1](../assets/a2.png)", parsed.ProseMarkdown);
        Assert.Contains("[图2](../assets/a3.png)", parsed.ProseMarkdown);
    }

    [Fact]
    public void ReminderScheduler_HandlesRecurrenceWeekdaysSnoozeAndSingleWakeCatchUp()
    {
        var scheduler = new ReminderScheduler();
        var tz = TimeSpan.FromHours(8);

        // Friday 2026-12-25 09:00 (+08:00)
        var fridayMorning = new DateTimeOffset(2026, 12, 25, 9, 0, 0, tz);
        var doc = new NoteDocument
        {
            Id = "standup",
            Title = "工作日复盘",
            RemindAt = fridayMorning,
            RemindRepeat = "weekdays"
        };

        // Wake up 3 hours late -> fires exactly ONCE
        var fridayNoon = fridayMorning.AddHours(3);
        var firstDue = scheduler.EvaluateDueReminders([doc], fridayNoon);
        Assert.Single(firstDue);

        var secondCheck = scheduler.EvaluateDueReminders([doc], fridayNoon.AddMinutes(5));
        Assert.Empty(secondCheck);

        // Acknowledge weekday reminder -> must skip Sat/Sun and land on Monday 2026-12-28 09:00
        scheduler.AcknowledgeOrAdvance(doc, fridayNoon);
        Assert.NotNull(doc.RemindAt);
        Assert.Equal(DayOfWeek.Monday, doc.RemindAt!.Value.DayOfWeek);
        Assert.Equal(new DateTimeOffset(2026, 12, 28, 9, 0, 0, tz), doc.RemindAt.Value);

        // ComputeNextWaitInterval returns exact wait duration (zero idle polling)
        var wait = scheduler.ComputeNextWaitInterval([doc], fridayNoon);
        Assert.NotNull(wait);
        Assert.True(wait!.Value > TimeSpan.FromDays(2));

        // Snooze 15m & 24h re-arm and preserve repeat rule + custom reminder note
        doc.RemindNote = "确认压测结果并汇总";
        var snoozed = scheduler.Snooze(doc, SnoozePreset.Minutes15, fridayNoon);
        Assert.Equal(fridayNoon.AddMinutes(15), snoozed);
        Assert.Equal("weekdays", doc.RemindRepeat);
        Assert.Equal("确认压测结果并汇总", doc.RemindNote);
        Assert.Single(scheduler.EvaluateDueReminders([doc], snoozed));

        var snoozed24h = scheduler.Snooze(doc, SnoozePreset.Hours24, fridayNoon);
        Assert.Equal(fridayNoon.AddHours(24), snoozed24h);

        // FrontMatterCodec lossless round-trip for remind_repeat & remind_note
        var serialized = FrontMatterCodec.Serialize(doc);
        Assert.Contains("remind_repeat: weekdays", serialized);
        Assert.Contains("remind_note: \"确认压测结果并汇总\"", serialized);
        var reparsed = FrontMatterCodec.Parse(serialized, Path.Combine(_tempDir, "standup.md"));
        Assert.Equal("weekdays", reparsed.RemindRepeat);
        Assert.Equal("确认压测结果并汇总", reparsed.RemindNote);
        Assert.Equal(snoozed24h, reparsed.RemindAt);
    }

    [Fact]
    public void WorkspaceStore_ArchiveUnarchiveRecoveryRestoreAndRetentionPruning()
    {
        using var store = new WorkspaceStore(_tempDir);
        var doc = store.CreateNote("阶段归档测试", "engineering");
        doc.Body = "归档保留内容";
        store.SaveNote(doc);

        // Archive -> disappears from active notes, appears in archive/
        store.ArchiveNote(doc);
        Assert.Empty(store.LoadAllActiveNotes());
        var archived = store.LoadArchivedNotes();
        Assert.Single(archived);

        // Unarchive -> returns to notes/
        var restored = store.UnarchiveNote(archived[0]);
        Assert.NotNull(restored);
        Assert.Single(store.LoadAllActiveNotes());
        Assert.Empty(store.LoadArchivedNotes());

        // Delete to recovery -> list & restore
        store.DeleteNoteToRecovery(restored!);
        Assert.Empty(store.LoadAllActiveNotes());
        var recItems = store.ListRecoveryItems();
        Assert.Single(recItems);
        Assert.Equal("已删便笺", recItems[0].Kind);
        Assert.True(recItems[0].CanRestoreAsNote);

        var recovered = store.RestoreDeletedNoteFromRecovery(recItems[0].FullPath);
        Assert.NotNull(recovered);
        Assert.Contains("归档保留内容", recovered!.Body);
        Assert.Single(store.LoadAllActiveNotes());

        // Expired recovery pruning (>30 days)
        string oldFile = Path.Combine(store.Paths.RecoveryDirectory, "old-deleted-20260101.md");
        string freshFile = Path.Combine(store.Paths.RecoveryDirectory, "fresh-deleted-20261229.md");
        File.WriteAllText(oldFile, "old");
        File.WriteAllText(freshFile, "fresh");
        File.SetLastWriteTime(oldFile, DateTime.Now.AddDays(-45));

        int pruned = store.PruneExpiredRecoveryFiles(retentionDaysOverride: 30);
        Assert.Equal(1, pruned);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(freshFile));
    }

    [Fact]
    public void WorkspaceStore_ExportSingleNotePackageIncludesOnlyReferencedAssets()
    {
        using var store = new WorkspaceStore(_tempDir);
        store.Config.Projects.Add(new ProjectConfig { Id = "research", Name = "研究", Color = "#7C3AED", Order = 1 });
        store.SaveConfig();

        byte[] fakePng1 = [137, 80, 78, 71, 13, 10, 26, 10, 1];
        byte[] fakePng2 = [137, 80, 78, 71, 13, 10, 26, 10, 2];
        string usedRel = store.SaveImageBytes(fakePng1, projectId: "research");
        string unusedRel = store.SaveImageBytes(fakePng2, projectId: "research");

        var doc = store.CreateNote("单篇导出测试", "research");
        doc.Body = $"关键结论见 [图1]({usedRel})\n\n---\n![图1]({usedRel})";
        store.SaveNote(doc);

        string zipPath = Path.Combine(_tempDir, "single-export.zip");
        int exportedAssets = store.ExportSingleNotePackage(doc, zipPath);

        Assert.Equal(1, exportedAssets);
        Assert.True(File.Exists(zipPath));

        using var zip = ZipFile.OpenRead(zipPath);
        Assert.Contains(zip.Entries, e => e.FullName == $"notes/研究/{Path.GetFileName(doc.FilePath)}");
        Assert.Contains(zip.Entries, e => e.FullName == $"notes/研究/assets/{Path.GetFileName(usedRel)}");
        Assert.DoesNotContain(zip.Entries, e => e.FullName == $"notes/研究/assets/{Path.GetFileName(unusedRel)}");
    }

    [Fact]
    public void WorkspaceStore_SimulatedCrashTempFileAndRapidSavesPreserveData()
    {
        using var store = new WorkspaceStore(_tempDir);
        var doc = store.CreateNote("可靠性压测", null);

        // Leave a simulated crashed .tmp file alongside real notes
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(doc.FilePath)!, $"{doc.Id}.md.99999.tmp"), "HALF_WRITTEN_CORRUPT");

        for (int i = 1; i <= 25; i++)
        {
            doc.Body = $"第 {i} 次原子保存内容";
            var res = store.SaveNote(doc);
            Assert.Equal(SaveOutcomeKind.Saved, res.Kind);
        }

        var active = store.LoadAllActiveNotes();
        Assert.Single(active);
        Assert.Equal("第 25 次原子保存内容", active[0].Body);
    }

    [Fact]
    public void MosaicPixelator_AveragesPixelsInsideRegionAndPreservesExterior()
    {
        const int w = 16, h = 16, stride = w * 4;
        var buf = new byte[h * stride];

        // Fill checkerboard inside (4..12, 4..12) and distinctive marker color outside
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * stride + x * 4;
                if (x >= 4 && x < 12 && y >= 4 && y < 12)
                {
                    byte v = ((x + y) % 2 == 0) ? (byte)20 : (byte)220;
                    buf[idx] = v;
                    buf[idx + 1] = v;
                    buf[idx + 2] = v;
                    buf[idx + 3] = 255;
                }
                else
                {
                    buf[idx] = 10;
                    buf[idx + 1] = 20;
                    buf[idx + 2] = 30;
                    buf[idx + 3] = 255;
                }
            }
        }

        MosaicPixelator.ApplyMosaicBgra32(buf, w, h, stride, rectX: 4, rectY: 4, rectWidth: 8, rectHeight: 8, blockSize: 4);

        // Inside region: every 4x4 block averaged (20 + 220) / 2 = 120
        for (int y = 4; y < 12; y++)
        {
            for (int x = 4; x < 12; x++)
            {
                int idx = y * stride + x * 4;
                Assert.Equal(120, buf[idx]);
                Assert.Equal(120, buf[idx + 1]);
                Assert.Equal(120, buf[idx + 2]);
                Assert.Equal(255, buf[idx + 3]);
            }
        }

        // Exterior pixels remain completely untouched
        Assert.Equal(10, buf[0]);
        Assert.Equal(20, buf[1]);
        Assert.Equal(30, buf[2]);
    }

    [Fact]
    public void StructuredBodyCodec_RoundTripsTrailingProseAfterTodosAndTable()
    {
        const string md = """
顶部说明文字。

- [x] 已完成待办 (2026-12-29)
- [ ] 待办二

待办下方续写的新文字，附带 [图2](../assets/b2.png)。

---
![图2](../assets/b2.png)
""";

        var parsed = StructuredBodyCodec.Parse(md);
        Assert.Equal("顶部说明文字。", parsed.ProseMarkdown);
        Assert.Equal(2, parsed.Todos.Count);
        Assert.Contains("待办下方续写的新文字", parsed.TrailingProseMarkdown);
        // Figure gap renumbering applies to trailing prose too (图2 -> 图1)
        Assert.Contains("[图1](../assets/b2.png)", parsed.TrailingProseMarkdown);

        var serialized = StructuredBodyCodec.Serialize(parsed);
        var reparsed = StructuredBodyCodec.Parse(serialized);
        Assert.Equal("顶部说明文字。", reparsed.ProseMarkdown);
        Assert.Equal(2, reparsed.Todos.Count);
        Assert.Contains("待办下方续写的新文字", reparsed.TrailingProseMarkdown);
        Assert.Single(reparsed.Images);
    }

    [Fact]
    public void WorkspaceStore_SnapshotsCreateCapAndSafeRestoreBackupCurrent()
    {
        using var store = new WorkspaceStore(_tempDir);
        var doc = store.CreateNote("快照回溯测试", "engineering");
        doc.Body = "版本 V1 初始内容";
        store.SaveNote(doc);

        var snapV1 = store.CreateSnapshot(doc, label: "v1-baseline", maxPerNoteOverride: 5);
        Assert.Equal("v1-baseline", snapV1.Label);

        // Create 7 more snapshots with rolling cap = 5 -> oldest beyond 5 are pruned
        for (int i = 2; i <= 8; i++)
        {
            Thread.Sleep(5);
            doc.Body = $"版本 V{i} 迭代内容";
            store.SaveNote(doc);
            store.CreateSnapshot(doc, label: $"v{i}", maxPerNoteOverride: 5);
        }

        var snaps = store.ListSnapshots(doc.Id);
        Assert.Equal(5, snaps.Count);
        Assert.Equal("v8", snaps[0].Label);

        // Mutate current note, then restore v4 -> current content must be backed up in recovery/
        doc.Body = "待回滚的误改内容";
        store.SaveNote(doc);

        var targetSnap = snaps.First(s => s.Label == "v4");
        var restored = store.RestoreSnapshot(doc, targetSnap.FullPath);

        Assert.Equal("版本 V4 迭代内容", restored.Body);
        var backups = Directory.GetFiles(store.Paths.RecoveryDirectory, "*-before-restore-*.md");
        Assert.Single(backups);
        Assert.Contains("待回滚的误改内容", File.ReadAllText(backups[0]));
    }

    [Fact]
    public void CliRunner_EndToEndJsonWorkflowCoversAllCommands()
    {
        string RunCli(params string[] cliArgs)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var fullArgs = cliArgs.Concat(["--workspace", _tempDir]).ToArray();
            int code = CliRunner.Execute(fullArgs, stdout, stderr);
            Assert.Equal(0, code);
            return stdout.ToString();
        }

        // 1. Create note via CLI
        var createJson = JsonDocument.Parse(RunCli(
            "create", "--title", "自动化协作断点", "--project", "engineering",
            "--status", "in_progress", "--next", "执行回归", "--body", "首行说明", "--source", "agent:executor"));
        Assert.True(createJson.RootElement.GetProperty("ok").GetBoolean());
        string id = createJson.RootElement.GetProperty("data").GetProperty("id").GetString()!;

        // 2. Append todo & trailing line
        var appendJson = JsonDocument.Parse(RunCli("append", id, "--todo", "复核基准数据", "--text", "补充结论行"));
        Assert.Contains("复核基准数据", appendJson.RootElement.GetProperty("data").GetProperty("body").GetString()!);
        Assert.Contains("补充结论行", appendJson.RootElement.GetProperty("data").GetProperty("trailing_prose").GetString()!);

        // 3. Update status & remind
        var statusJson = JsonDocument.Parse(RunCli("status", id, "waiting_review", "--next", "等待人工验收", "--source", "agent:reviewer"));
        Assert.Equal("waiting_review", statusJson.RootElement.GetProperty("data").GetProperty("status").GetString());

        var remindJson = JsonDocument.Parse(RunCli("remind", id, "--at", "1h", "--repeat", "daily", "--note", "提醒验收"));
        Assert.Equal("提醒验收", remindJson.RootElement.GetProperty("data").GetProperty("remind_note").GetString());
        Assert.Equal("daily", remindJson.RootElement.GetProperty("data").GetProperty("remind_repeat").GetString());

        // 4. List & Search
        var listJson = JsonDocument.Parse(RunCli("list", "--status", "waiting_review"));
        Assert.Equal(1, listJson.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        var searchJson = JsonDocument.Parse(RunCli("search", "提醒验收", "--filter", "review"));
        Assert.Equal(1, searchJson.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        // 5. Snapshot, list snapshots & restore
        var snapJson = JsonDocument.Parse(RunCli("snapshot", id, "--label", "pre-archive"));
        string snapFile = snapJson.RootElement.GetProperty("data").GetProperty("file_name").GetString()!;
        var snapsList = JsonDocument.Parse(RunCli("snapshots", id));
        Assert.Equal(1, snapsList.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        RunCli("append", id, "--text", "临时试验行");
        var restoredJson = JsonDocument.Parse(RunCli("restore-snapshot", id, snapFile));
        Assert.DoesNotContain("临时试验行", restoredJson.RootElement.GetProperty("data").GetProperty("body").GetString()!);

        // 6. Projects & Move across isolated group directories
        var projJson = JsonDocument.Parse(RunCli("projects"));
        Assert.Equal(1, projJson.RootElement.GetProperty("data").GetProperty("count").GetInt32()); // Default: Drafts only!

        var moveDraftJson = JsonDocument.Parse(RunCli("move", id, "--draft"));
        Assert.Equal("草稿", moveDraftJson.RootElement.GetProperty("data").GetProperty("folder").GetString());
        Assert.Contains($"{Path.DirectorySeparatorChar}草稿{Path.DirectorySeparatorChar}", moveDraftJson.RootElement.GetProperty("data").GetProperty("file_path").GetString()!);

        var moveResearchJson = JsonDocument.Parse(RunCli("move", id, "--project", "research"));
        Assert.Equal("research", moveResearchJson.RootElement.GetProperty("data").GetProperty("folder").GetString());
        Assert.Contains($"{Path.DirectorySeparatorChar}research{Path.DirectorySeparatorChar}", moveResearchJson.RootElement.GetProperty("data").GetProperty("file_path").GetString()!);

        // 7. Archive & Unarchive
        RunCli("archive", id);
        var activeAfterArchive = JsonDocument.Parse(RunCli("list"));
        Assert.Equal(0, activeAfterArchive.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        var archivedList = JsonDocument.Parse(RunCli("list", "--archived"));
        Assert.Equal(1, archivedList.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        RunCli("unarchive", id);
        var activeAfterRestore = JsonDocument.Parse(RunCli("list"));
        Assert.Equal(1, activeAfterRestore.RootElement.GetProperty("data").GetProperty("count").GetInt32());
    }

    [Fact]
    public void CollaborationStress_AlternatingDesktopAndCliEditsPreserveUnknownYamlAndBlockCollisions()
    {
        using var store = new WorkspaceStore(_tempDir);
        var doc = store.CreateNote("人机并发压测", "research");
        // Inject unknown YAML field + comment as an external Agent might
        string raw = File.ReadAllText(doc.FilePath).Replace(
            "source: manual",
            "source: manual\n# agent-managed metadata\nagent_session_id: \"sess-98765\"");
        File.WriteAllText(doc.FilePath, raw);
        doc = store.LoadNote(doc.FilePath)!;

        // 10 rounds of non-overlapping CLI status update + Desktop body edit -> clean auto-merge & unknown YAML preserved
        for (int i = 1; i <= 10; i++)
        {
            using var so = new StringWriter();
            using var se = new StringWriter();
            int rc = CliRunner.Execute(["status", doc.Id, i % 2 == 0 ? "waiting_review" : "in_progress", "--next", $"步骤 {i}", "--workspace", _tempDir], so, se);
            Assert.Equal(0, rc);

            doc.Body = $"桌面端第 {i} 轮正文更新";
            var outcome = store.SaveNote(doc);
            Assert.Equal(SaveOutcomeKind.MergedAndSaved, outcome.Kind);
            doc = outcome.Document;
        }

        string diskAfterMerge = File.ReadAllText(doc.FilePath);
        Assert.Contains("# agent-managed metadata", diskAfterMerge);
        Assert.Contains("agent_session_id: \"sess-98765\"", diskAfterMerge);
        Assert.Contains("桌面端第 10 轮正文更新", diskAfterMerge);

        // True body collision -> CLI appends to body while Desktop also edits body -> must freeze without silent overwrite
        using (var so = new StringWriter())
        using (var se = new StringWriter())
        {
            Assert.Equal(0, CliRunner.Execute(["append", doc.Id, "--text", "外部 CLI 并发写入行", "--workspace", _tempDir], so, se));
        }

        doc.Body = "桌面端未保存的冲突改写";
        var collision = store.SaveNote(doc);
        Assert.Equal(SaveOutcomeKind.ConflictFrozen, collision.Kind);
        Assert.Contains("外部 CLI 并发写入行", File.ReadAllText(doc.FilePath));
    }

    [Fact]
    public void WorkspaceStore_IsolatesNotesByGroupFoldersReadableFilenamesAndRelocatesOnMoveRenameAndDelete()
    {
        using var store = new WorkspaceStore(_tempDir);

        // Fresh workspace defaults to Drafts ONLY (no hardcoded engineering/research/operations bloat)
        Assert.Empty(store.Config.Projects);
        Assert.True(Directory.Exists(Path.Combine(store.Paths.NotesDirectory, "草稿")));
        Assert.Single(Directory.GetDirectories(store.Paths.NotesDirectory));

        // User adds custom project groups on demand -> directories created immediately
        store.Config.Projects.Add(new ProjectConfig { Id = "engineering", Name = "工程", Color = "#2563EB", Order = 1 });
        store.Config.Projects.Add(new ProjectConfig { Id = "research", Name = "研究", Color = "#7C3AED", Order = 2 });
        store.SaveConfig();

        Assert.True(Directory.Exists(Path.Combine(store.Paths.NotesDirectory, "工程")));
        Assert.True(Directory.Exists(Path.Combine(store.Paths.NotesDirectory, "研究")));

        // Readable Chinese filenames under isolated directories + co-located per-group assets
        var draft = store.CreateNote("临时排查记录", null);
        Assert.StartsWith("临时排查记录-", Path.GetFileNameWithoutExtension(draft.FilePath));
        Assert.Equal("草稿", Path.GetFileName(Path.GetDirectoryName(draft.FilePath)));

        string draftShotRel = store.SaveImageBytes([137, 80, 78, 71, 13, 10, 26, 10, 7], projectId: null);
        Assert.StartsWith("./assets/", draftShotRel);
        string draftShotName = Path.GetFileName(draftShotRel);
        string expectedDraftShotFull = Path.Combine(store.Paths.NotesDirectory, "草稿", "assets", draftShotName);
        Assert.True(File.Exists(expectedDraftShotFull));
        draft.Body = $"截图证据\n\n---\n![图1]({draftShotRel})";
        store.SaveNote(draft);

        var eng = store.CreateNote("后端接口重构", "engineering");
        Assert.StartsWith("后端接口重构-", Path.GetFileNameWithoutExtension(eng.FilePath));
        Assert.Equal("工程", Path.GetFileName(Path.GetDirectoryName(eng.FilePath)));

        // Reassign draft -> engineering physically relocates BOTH markdown AND its unshared screenshot!
        string oldDraftPath = draft.FilePath;
        draft.Project = "engineering";
        var moveRes = store.SaveNote(draft);
        Assert.Equal(SaveOutcomeKind.Saved, moveRes.Kind);
        Assert.False(File.Exists(oldDraftPath));
        Assert.True(File.Exists(draft.FilePath));
        Assert.Equal("工程", Path.GetFileName(Path.GetDirectoryName(draft.FilePath)));
        Assert.False(File.Exists(expectedDraftShotFull));
        Assert.True(File.Exists(Path.Combine(store.Paths.NotesDirectory, "工程", "assets", draftShotName)));

        // Rename project "工程" -> "后端研发" moves folder, notes AND co-located assets seamlessly
        var engProj = store.Config.Projects.First(p => p.Id == "engineering");
        var movedMap = store.RenameProjectDirectory(engProj, "后端研发");
        Assert.Equal(2, movedMap.Count);
        Assert.False(Directory.Exists(Path.Combine(store.Paths.NotesDirectory, "工程")));
        Assert.True(Directory.Exists(Path.Combine(store.Paths.NotesDirectory, "后端研发")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(store.Paths.NotesDirectory, "后端研发"), "*.md").Length);
        Assert.True(File.Exists(Path.Combine(store.Paths.NotesDirectory, "后端研发", "assets", draftShotName)));

        // Delete project "后端研发" safely relocates all notes & screenshots back to Drafts (草稿) and removes empty folder
        var delMoved = store.DeleteProject(engProj);
        Assert.Equal(2, delMoved.Count);
        Assert.False(Directory.Exists(Path.Combine(store.Paths.NotesDirectory, "后端研发")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(store.Paths.NotesDirectory, "草稿"), "*.md").Length);
        Assert.True(File.Exists(Path.Combine(store.Paths.NotesDirectory, "草稿", "assets", draftShotName)));

        // Bare Markdown file dropped directly into notes/研究/ by external Agent auto-infers project = research
        string droppedPath = Path.Combine(store.Paths.NotesDirectory, "研究", "agent-report.md");
        File.WriteAllText(droppedPath, "# Agent 实验总结\n\n- [ ] 待人工审核\n");
        var loadedDropped = store.LoadNote(droppedPath);
        Assert.NotNull(loadedDropped);
        Assert.Equal("research", loadedDropped!.Project);
    }

    [Fact]
    public void WorkspaceStore_WatcherDoesNotFireFalseExternalDeleteOnAtomicSaveOrRelocate()
    {
        using var store = new WorkspaceStore(_tempDir);
        var falseDeletes = new List<string>();
        store.ExternalFileDeleted += (_, p) => { lock (falseDeletes) falseDeletes.Add(p); };
        store.StartWatching();

        var doc = store.CreateNote("截图保存监听测试", null);
        for (int i = 0; i < 4; i++)
        {
            string rel = store.SaveImageBytes([137, 80, 78, 71, (byte)i], doc.Project);
            doc.Body = $"第 {i} 次更新\n\n---\n![图1]({rel})";
            store.SaveNote(doc); // Exercises File.Replace on Windows NTFS
        }

        // Also relocate from 草稿 -> 工程
        doc.Project = "engineering";
        store.SaveNote(doc);

        Thread.Sleep(500);
        Assert.Empty(falseDeletes);
    }

    [Fact]
    public void WorkspaceBootstrap_HandlesFirstRunCustomPortableAndOverrideResolution()
    {
        string exeDir = Path.Combine(_tempDir, "app-dir");
        string bootDir = Path.Combine(_tempDir, "localappdata");
        string customDir = Path.Combine(_tempDir, "my-notes");
        Directory.CreateDirectory(exeDir);

        // 1. Clean first run -> returns false so desktop launches FirstRunWizardWindow
        Assert.False(WorkspaceBootstrap.TryResolveExistingWorkspace(
            cliOverride: null, out _, out _, envOverride: "", baseDir: exeDir, bootstrapDirOverride: bootDir));

        // 2. Save custom directory selection -> persists bootstrap.json and resolves cleanly next startup
        WorkspaceBootstrap.SaveSelection(customDir, isPortable: false, baseDir: exeDir, bootstrapDirOverride: bootDir);
        Assert.True(Directory.Exists(customDir));
        Assert.True(WorkspaceBootstrap.TryResolveExistingWorkspace(
            cliOverride: null, out string resolvedCustom, out bool isPort1, envOverride: "", baseDir: exeDir, bootstrapDirOverride: bootDir));
        Assert.Equal(Path.GetFullPath(customDir), resolvedCustom);
        Assert.False(isPort1);

        // 3. Portable WorkNotes\ in a fresh exe dir wins with zero bootstrap.json dependency
        string usbExeDir = Path.Combine(_tempDir, "usb-dir");
        string usbWorkNotes = Path.Combine(usbExeDir, "WorkNotes");
        Directory.CreateDirectory(usbWorkNotes);
        Assert.True(WorkspaceBootstrap.TryResolveExistingWorkspace(
            cliOverride: null, out string resolvedUsb, out bool isPortUsb, envOverride: "", baseDir: usbExeDir, bootstrapDirOverride: bootDir));
        Assert.Equal(Path.GetFullPath(usbWorkNotes), resolvedUsb);
        Assert.True(isPortUsb);

        // 4. Switching away from usbExeDir to customDir overrides ONLY usbExeDir while another portable dir still works
        WorkspaceBootstrap.SaveSelection(customDir, isPortable: false, baseDir: usbExeDir, bootstrapDirOverride: bootDir);
        Assert.True(WorkspaceBootstrap.TryResolveExistingWorkspace(
            cliOverride: null, out string resolvedAfterSwitch, out bool isPortAfterSwitch, envOverride: "", baseDir: usbExeDir, bootstrapDirOverride: bootDir));
        Assert.Equal(Path.GetFullPath(customDir), resolvedAfterSwitch);
        Assert.False(isPortAfterSwitch);
    }

    [Fact]
    public void WorkspaceStore_MigratesLegacyFlatNotesAndUpgradesRelativeAssetLinks()
    {
        // Seed a legacy flat workspace layout (v0.1–v0.3.0) with config.json BEFORE opening WorkspaceStore
        string notesDir = Path.Combine(_tempDir, "notes");
        string assetsDir = Path.Combine(_tempDir, "assets");
        Directory.CreateDirectory(notesDir);
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(_tempDir, "config.json"), """
{
  "schema_version": 1,
  "projects": [
    { "id": "engineering", "name": "工程", "color": "#2563EB", "order": 1 }
  ]
}
""");

        string assetFile = Path.Combine(assetsDir, "20261229-legacy.png");
        File.WriteAllBytes(assetFile, [137, 80, 78, 71, 13, 10, 26, 10]);

        string flatEng = Path.Combine(notesDir, "note-20261229-095403.md");
        File.WriteAllText(flatEng, """
---
schema_version: 1
id: note-20261229-095403
project: engineering
title: 历史平铺便笺
status: in_progress
updated_at: "2026-12-29T09:54:03+08:00"
source: manual
---

参考截图 [图1](../assets/20261229-legacy.png)

---
![图1](../assets/20261229-legacy.png)
""");

        string flatDraft = Path.Combine(notesDir, "note-20261229-095404.md");
        File.WriteAllText(flatDraft, """
---
schema_version: 1
id: note-20261229-095404
project: null
title: 历史草稿
status: in_progress
updated_at: "2026-12-29T09:54:04+08:00"
source: manual
---

草稿内容
""");

        using var store = new WorkspaceStore(_tempDir);

        // Flat root files migrated automatically into isolated group folders
        Assert.Empty(Directory.GetFiles(notesDir, "*.md", SearchOption.TopDirectoryOnly));
        string migratedEng = Path.Combine(notesDir, "工程", "note-20261229-095403.md");
        string migratedDraft = Path.Combine(notesDir, "草稿", "note-20261229-095404.md");
        Assert.True(File.Exists(migratedEng));
        Assert.True(File.Exists(migratedDraft));

        // Legacy root assets/ migrated into group notes/工程/assets/ and links upgraded to ./assets/
        string migratedRaw = File.ReadAllText(migratedEng);
        string migratedAsset = Path.Combine(notesDir, "工程", "assets", "20261229-legacy.png");
        Assert.True(File.Exists(migratedAsset));
        Assert.False(File.Exists(assetFile));
        Assert.Contains("[图1](./assets/20261229-legacy.png)", migratedRaw);
        Assert.Contains("![图1](./assets/20261229-legacy.png)", migratedRaw);
        Assert.Equal(migratedAsset, store.ResolveAssetFullPath("./assets/20261229-legacy.png", migratedEng));
        Assert.Equal(0, store.CleanupUnreferencedAssetsToRecovery());
    }

    [Fact]
    public void Issue7_B2_UnarchiveAndRecoveryRestoreNormalizeLegacyAssetLinksToLocalAssets()
    {
        using var store = new WorkspaceStore(_tempDir);
        store.Config.Projects.Add(new ProjectConfig { Id = "engineering", Name = "工程", Color = "#007AFF", Order = 1 });
        store.SaveConfig();

        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 42];
        string rel = store.SaveImageBytes(png, projectId: "engineering");
        string imgName = Path.GetFileName(rel);

        var note = store.CreateNote("归档链接测试", "engineering");
        // Seed legacy ../assets/ & ../../assets/ links to verify normalization on unarchive and recovery restore
        note.Body = $"内联参考 [图1](../assets/{imgName})\n\n---\n![图1](../../assets/{imgName})";
        store.SaveNote(note);

        // Archive -> Unarchive must relocate asset and rewrite BOTH legacy formats to ./assets/ (never ../../assets/)
        store.ArchiveNote(note);
        var archived = store.LoadArchivedNotes();
        Assert.Single(archived);

        var unarchived = store.UnarchiveNote(archived[0]);
        Assert.NotNull(unarchived);
        string unarchivedRaw = File.ReadAllText(unarchived!.FilePath);
        Assert.Contains($"[图1](./assets/{imgName})", unarchivedRaw);
        Assert.Contains($"![图1](./assets/{imgName})", unarchivedRaw);
        Assert.DoesNotContain("](../assets/", unarchivedRaw);
        Assert.DoesNotContain("](../../assets/", unarchivedRaw);
        Assert.True(File.Exists(store.ResolveAssetFullPath($"./assets/{imgName}", unarchived.FilePath)));

        // Seed a legacy deleted note in recovery/ whose image sits in root assets/ -> Restore copies asset & upgrades links to ./assets/
        Directory.CreateDirectory(store.Paths.AssetsDirectory);
        string legacyImg = "20261229-rec-legacy.png";
        File.WriteAllBytes(Path.Combine(store.Paths.AssetsDirectory, legacyImg), png);
        string recFile = Path.Combine(store.Paths.RecoveryDirectory, "legacy-deleted-20261229-120000.md");
        File.WriteAllText(recFile, $"""
---
schema_version: 1
id: legacy-rec
project: engineering
title: 回收站恢复链接测试
status: in_progress
updated_at: "2026-12-29T12:00:00+08:00"
source: manual
---

引用 [图1](../assets/{legacyImg})

---
![图1](../../assets/{legacyImg})
""");

        var restored = store.RestoreDeletedNoteFromRecovery(recFile);
        Assert.NotNull(restored);
        string restoredRaw = File.ReadAllText(restored!.FilePath);
        Assert.Contains($"[图1](./assets/{legacyImg})", restoredRaw);
        Assert.Contains($"![图1](./assets/{legacyImg})", restoredRaw);
        Assert.DoesNotContain("](../assets/", restoredRaw);
        Assert.DoesNotContain("](../../assets/", restoredRaw);
        Assert.True(File.Exists(Path.Combine(store.Paths.NotesDirectory, "工程", "assets", legacyImg)));
    }

    [Fact]
    public void Issue7_B4_B5_B8_CustomStatusExcludedFromActionableDualThemePaletteAndPortableDetection()
    {
        using var store = new WorkspaceStore(_tempDir);
        store.Config.CustomStatuses.Add(new CustomStatusConfig { Id = "urgent-exp", Name = "紧急实验", Color = "#E11D48" });
        store.SaveConfig();

        var builtInInProg = store.CreateNote("内置进行中", null);
        builtInInProg.StatusKey = "in_progress";
        store.SaveNote(builtInInProg);

        var customNote = store.CreateNote("自定义状态便笺", null);
        customNote.StatusKey = "urgent-exp";
        store.SaveNote(customNote);

        var allNotes = store.LoadAllActiveNotes();

        // B4: custom status must NOT pollute actionable / waiting / review filters
        var actionable = store.Search(allNotes, null, "actionable");
        Assert.Single(actionable);
        Assert.Equal(builtInInProg.Id, actionable[0].Id);

        Assert.Empty(store.Search(allNotes, null, "waiting"));
        Assert.Empty(store.Search(allNotes, null, "review"));
        Assert.Equal(2, store.Search(allNotes, null, "all").Count);
        Assert.Single(store.Search(allNotes, "紧急实验", "all"));

        // B5: dual-theme status palette produces distinct light vs dark surfaces
        var lightBuiltIn = NoteStatusCodec.Resolve("in_progress", store.Config.CustomStatuses, isDark: false);
        var darkBuiltIn = NoteStatusCodec.Resolve("in_progress", store.Config.CustomStatuses, isDark: true);
        Assert.NotEqual(lightBuiltIn.BackgroundHex, darkBuiltIn.BackgroundHex);
        Assert.NotEqual(lightBuiltIn.ForegroundHex, darkBuiltIn.ForegroundHex);

        var lightCustom = NoteStatusCodec.Resolve("urgent-exp", store.Config.CustomStatuses, isDark: false);
        var darkCustom = NoteStatusCodec.Resolve("urgent-exp", store.Config.CustomStatuses, isDark: true);
        Assert.NotEqual(lightCustom.BackgroundHex, darkCustom.BackgroundHex);
        Assert.NotEqual(lightCustom.ForegroundHex, darkCustom.ForegroundHex);

        // B8: portable workspace detection distinguishes WorkNotes\ next to exe from custom directories
        string fakeExeDir = Path.Combine(_tempDir, "portable-app");
        string portableDir = Path.Combine(fakeExeDir, "WorkNotes");
        string customDir = Path.Combine(_tempDir, "Documents", "LuMemo");
        Assert.True(WorkspaceBootstrap.IsPortableWorkspacePath(portableDir, baseDir: fakeExeDir));
        Assert.False(WorkspaceBootstrap.IsPortableWorkspacePath(customDir, baseDir: fakeExeDir));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
