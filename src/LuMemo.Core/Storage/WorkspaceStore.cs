using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LuMemo.Core.Markdown;
using LuMemo.Core.Models;

namespace LuMemo.Core.Storage;

public enum SaveOutcomeKind
{
    Saved,
    MergedAndSaved,
    ConflictFrozen
}

public sealed record SaveOutcome(SaveOutcomeKind Kind, NoteDocument Document, string? Message = null);

public sealed record RecoveryItemInfo(
    string FileName,
    string FullPath,
    string Kind,
    long SizeBytes,
    DateTimeOffset LastWriteTime,
    bool CanRestoreAsNote);

public sealed record NoteSnapshotInfo(
    string FileName,
    string FullPath,
    string? Label,
    DateTimeOffset CreatedAt,
    long SizeBytes);

public sealed class WorkspaceStore : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ConcurrentDictionary<string, (string Sha256, DateTimeOffset WrittenAt)> _recentSelfWrites =
        new(StringComparer.OrdinalIgnoreCase);

    private FileSystemWatcher? _watcher;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounceTokens =
        new(StringComparer.OrdinalIgnoreCase);

    public WorkspaceStore(string rootDirectory)
    {
        Paths = new WorkspacePaths(rootDirectory);
        Paths.EnsureCreated();
        Config = LoadOrCreateConfig();
    }

    public WorkspacePaths Paths { get; }
    public WorkspaceConfig Config { get; private set; }

    public event EventHandler<string>? ExternalFileChanged;
    public event EventHandler<string>? ExternalFileDeleted;

    public WorkspaceConfig LoadOrCreateConfig()
    {
        if (File.Exists(Paths.ConfigFilePath))
        {
            try
            {
                var json = File.ReadAllText(Paths.ConfigFilePath, Utf8NoBom);
                var cfg = JsonSerializer.Deserialize<WorkspaceConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    Config = cfg;
                    return cfg;
                }
            }
            catch
            {
                // Keep defaults if config.json is unreadable; preserve broken file in recovery.
                var backup = Path.Combine(Paths.RecoveryDirectory, $"config-corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(Paths.ConfigFilePath, backup, overwrite: true);
            }
        }

        Config = new WorkspaceConfig();
        SaveConfig();
        return Config;
    }

    public void SaveConfig()
    {
        Paths.EnsureCreated();
        var json = JsonSerializer.Serialize(Config, JsonOptions);
        AtomicWriteText(Paths.ConfigFilePath, json);
    }

    public List<NoteDocument> LoadAllActiveNotes()
    {
        Paths.EnsureCreated();
        var results = new List<NoteDocument>();
        foreach (var file in Directory.EnumerateFiles(Paths.NotesDirectory, "*.md", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var raw = ReadAllTextShared(file);
                results.Add(FrontMatterCodec.Parse(raw, file));
            }
            catch
            {
                // Skip transiently locked file; watcher will re-deliver.
            }
        }

        results.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        return results;
    }

    public NoteDocument? LoadNote(string filePath)
    {
        if (!File.Exists(filePath))
            return null;
        var raw = ReadAllTextShared(filePath);
        return FrontMatterCodec.Parse(raw, filePath);
    }

    public NoteDocument CreateNote(string title, string? projectId = null, bool withCheckpointSkeleton = false)
    {
        Paths.EnsureCreated();
        string slug = SanitizeId(title);
        string uniqueId = $"{slug}-{DateTime.Now:yyyyMMdd-HHmmss}";
        string filePath = Path.Combine(Paths.NotesDirectory, $"{uniqueId}.md");
        int counter = 1;
        while (File.Exists(filePath))
        {
            uniqueId = $"{slug}-{DateTime.Now:yyyyMMdd-HHmmss}-{counter++}";
            filePath = Path.Combine(Paths.NotesDirectory, $"{uniqueId}.md");
        }

        string body = withCheckpointSkeleton
            ? "- [ ] \n\n| 事项 | 进度 | 备注 |\n| --- | --- | --- |\n|  |  |  |"
            : "";

        var doc = new NoteDocument
        {
            SchemaVersion = 1,
            Id = uniqueId,
            Project = string.IsNullOrWhiteSpace(projectId) ? null : projectId,
            Title = string.IsNullOrWhiteSpace(title) ? "快速草稿" : title.Trim(),
            Status = NoteStatus.InProgress,
            UpdatedAt = DateTimeOffset.Now,
            Source = "manual",
            Body = body,
            FilePath = filePath
        };

        var serialized = FrontMatterCodec.Serialize(doc);
        WriteAndTrack(doc, serialized);
        return doc;
    }

    /// <summary>
    /// Saves a note atomically with optimistic SHA-256 verification.
    /// Attempts clean non-overlapping field/body merge if disk changed;
    /// freezes auto-save without overwriting on genuine conflict.
    /// </summary>
    public SaveOutcome SaveNote(NoteDocument doc, bool updateTimestamp = true)
    {
        Paths.EnsureCreated();
        if (string.IsNullOrWhiteSpace(doc.FilePath))
            doc.FilePath = Path.Combine(Paths.NotesDirectory, $"{doc.Id}.md");

        if (doc.IsConflictFrozen)
            return new SaveOutcome(SaveOutcomeKind.ConflictFrozen, doc, "当前便笺处于冲突暂停状态，等待用户确认。");

        if (File.Exists(doc.FilePath) && !string.IsNullOrEmpty(doc.BaseSha256))
        {
            string diskRaw = ReadAllTextShared(doc.FilePath);
            string diskHash = FrontMatterCodec.ComputeSha256(diskRaw);

            if (!string.Equals(diskHash, doc.BaseSha256, StringComparison.Ordinal))
            {
                // Try clean non-overlapping 3-way merge: Front Matter vs Body.
                if (TryMergeNonOverlapping(doc, diskRaw, out var mergedDoc))
                {
                    if (updateTimestamp)
                        mergedDoc.UpdatedAt = DateTimeOffset.Now;
                    string mergedText = FrontMatterCodec.Serialize(mergedDoc);
                    WriteAndTrack(mergedDoc, mergedText);
                    return new SaveOutcome(SaveOutcomeKind.MergedAndSaved, mergedDoc, "已自动合并无冲突的外部更新。");
                }

                // True collision: freeze auto-save (block overwrite) and keep both versions intact.
                doc.IsConflictFrozen = true;
                doc.ConflictExternalContent = diskRaw;
                return new SaveOutcome(SaveOutcomeKind.ConflictFrozen, doc, "检测到外部修改碰撞，已暂停自动保存。");
            }
        }

        if (updateTimestamp)
            doc.UpdatedAt = DateTimeOffset.Now;

        string serialized = FrontMatterCodec.Serialize(doc);
        WriteAndTrack(doc, serialized);
        return new SaveOutcome(SaveOutcomeKind.Saved, doc);
    }

    public NoteDocument ResolveConflictKeepLocal(NoteDocument doc)
    {
        if (!string.IsNullOrEmpty(doc.ConflictExternalContent))
            WriteRecoveryBackup(doc.Id, "external", doc.ConflictExternalContent);

        doc.IsConflictFrozen = false;
        doc.ConflictExternalContent = null;
        doc.HasExternalUpdate = false;
        doc.UpdatedAt = DateTimeOffset.Now;

        string serialized = FrontMatterCodec.Serialize(doc);
        WriteAndTrack(doc, serialized);
        return doc;
    }

    public NoteDocument ResolveConflictUseExternal(NoteDocument doc)
    {
        string localSnapshot = FrontMatterCodec.Serialize(doc);
        WriteRecoveryBackup(doc.Id, "local", localSnapshot);

        string diskRaw = doc.ConflictExternalContent ?? (File.Exists(doc.FilePath) ? ReadAllTextShared(doc.FilePath) : localSnapshot);
        var fresh = FrontMatterCodec.Parse(diskRaw, doc.FilePath);
        fresh.IsConflictFrozen = false;
        fresh.ConflictExternalContent = null;
        fresh.HasExternalUpdate = false;
        return fresh;
    }

    public string SaveImageBytes(byte[] pngBytes, string extension = ".png")
    {
        Paths.EnsureCreated();
        string hashHex = Convert.ToHexString(SHA256.HashData(pngBytes))[..6].ToLowerInvariant();
        string fileName = $"{DateTime.Now:yyyyMMdd-HHmmss}-{hashHex}{extension}";
        string destPath = Path.Combine(Paths.AssetsDirectory, fileName);

        int suffix = 1;
        while (File.Exists(destPath))
        {
            fileName = $"{DateTime.Now:yyyyMMdd-HHmmss}-{hashHex}-{suffix++}{extension}";
            destPath = Path.Combine(Paths.AssetsDirectory, fileName);
        }

        string tmpPath = $"{destPath}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(tmpPath, pngBytes);
        File.Move(tmpPath, destPath, overwrite: true);

        return $"../assets/{fileName}";
    }

    public string ResolveAssetFullPath(string relativePath)
    {
        string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(Paths.NotesDirectory, normalized));
    }

    public void ArchiveNote(NoteDocument doc)
    {
        Paths.EnsureCreated();
        if (!File.Exists(doc.FilePath))
            return;

        string dest = Path.Combine(Paths.ArchiveDirectory, Path.GetFileName(doc.FilePath));
        File.Move(doc.FilePath, dest, overwrite: true);
        doc.FilePath = dest;
    }

    public List<NoteDocument> LoadArchivedNotes()
    {
        Paths.EnsureCreated();
        var results = new List<NoteDocument>();
        foreach (var file in Directory.EnumerateFiles(Paths.ArchiveDirectory, "*.md", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var raw = ReadAllTextShared(file);
                results.Add(FrontMatterCodec.Parse(raw, file));
            }
            catch { }
        }
        results.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        return results;
    }

    public NoteDocument? UnarchiveNote(NoteDocument archivedDoc)
    {
        Paths.EnsureCreated();
        if (!File.Exists(archivedDoc.FilePath))
            return null;

        string fileName = Path.GetFileName(archivedDoc.FilePath);
        string dest = Path.Combine(Paths.NotesDirectory, fileName);
        if (File.Exists(dest))
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            dest = Path.Combine(Paths.NotesDirectory, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        }

        File.Move(archivedDoc.FilePath, dest, overwrite: false);
        return LoadNote(dest);
    }

    public void DeleteNoteToRecovery(NoteDocument doc)
    {
        Paths.EnsureCreated();
        if (!File.Exists(doc.FilePath))
            return;

        string name = $"{doc.Id}-deleted-{DateTime.Now:yyyyMMdd-HHmmss}.md";
        string dest = Path.Combine(Paths.RecoveryDirectory, name);
        File.Move(doc.FilePath, dest, overwrite: true);
    }

    public List<RecoveryItemInfo> ListRecoveryItems()
    {
        Paths.EnsureCreated();
        var list = new List<RecoveryItemInfo>();
        foreach (var file in Directory.EnumerateFiles(Paths.RecoveryDirectory))
        {
            var fi = new FileInfo(file);
            if (fi.Name.StartsWith(".", StringComparison.Ordinal))
                continue;

            string kind;
            bool canRestore = false;
            if (fi.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                if (fi.Name.Contains("-deleted-", StringComparison.OrdinalIgnoreCase))
                {
                    kind = "已删便笺";
                    canRestore = true;
                }
                else if (fi.Name.Contains("-conflict-", StringComparison.OrdinalIgnoreCase))
                {
                    kind = "冲突备份";
                    canRestore = true;
                }
                else
                {
                    kind = "便笺备份";
                    canRestore = true;
                }
            }
            else if (fi.Name.StartsWith("orphan-", StringComparison.OrdinalIgnoreCase))
            {
                kind = "孤儿图片";
            }
            else
            {
                kind = "其他备份";
            }

            list.Add(new RecoveryItemInfo(fi.Name, fi.FullName, kind, fi.Length, fi.LastWriteTime, canRestore));
        }

        list.Sort((a, b) => b.LastWriteTime.CompareTo(a.LastWriteTime));
        return list;
    }

    public NoteDocument? RestoreDeletedNoteFromRecovery(string recoveryFilePath)
    {
        Paths.EnsureCreated();
        if (!File.Exists(recoveryFilePath))
            return null;

        var parsed = LoadNote(recoveryFilePath);
        if (parsed == null)
            return null;

        string targetId = string.IsNullOrWhiteSpace(parsed.Id) ? SanitizeId(parsed.Title) : parsed.Id;
        string dest = Path.Combine(Paths.NotesDirectory, $"{targetId}.md");
        int suffix = 1;
        while (File.Exists(dest))
        {
            string uniqueId = $"{targetId}-restored-{suffix++}";
            dest = Path.Combine(Paths.NotesDirectory, $"{uniqueId}.md");
            parsed.Id = uniqueId;
        }

        parsed.FilePath = dest;
        parsed.UpdatedAt = DateTimeOffset.Now;
        var serialized = FrontMatterCodec.Serialize(parsed);
        WriteAndTrack(parsed, serialized);
        File.Delete(recoveryFilePath);
        return LoadNote(dest);
    }

    public int PruneExpiredRecoveryFiles(int? retentionDaysOverride = null)
    {
        Paths.EnsureCreated();
        int days = Math.Max(1, retentionDaysOverride ?? Config.Recovery.RetentionDays);
        var cutoff = DateTime.Now.AddDays(-days);
        int deleted = 0;

        foreach (var file in Directory.EnumerateFiles(Paths.RecoveryDirectory))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith(".", StringComparison.Ordinal) || name.Equals("ui-error.log", StringComparison.OrdinalIgnoreCase))
                continue;

            var info = new FileInfo(file);
            if (info.LastWriteTime < cutoff)
            {
                try
                {
                    info.Delete();
                    deleted++;
                }
                catch { }
            }
        }
        return deleted;
    }

    public int EmptyRecovery()
    {
        Paths.EnsureCreated();
        int deleted = 0;
        foreach (var file in Directory.EnumerateFiles(Paths.RecoveryDirectory))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith(".", StringComparison.Ordinal))
                continue;
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch { }
        }
        return deleted;
    }

    public int ExportSingleNotePackage(NoteDocument doc, string destinationZipPath)
    {
        Paths.EnsureCreated();
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        int assetCount = 0;
        using var zip = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);

        string noteContent = File.Exists(doc.FilePath)
            ? ReadAllTextShared(doc.FilePath)
            : FrontMatterCodec.Serialize(doc);

        var noteEntry = zip.CreateEntry($"notes/{doc.Id}.md", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(noteEntry.Open(), Utf8NoBom))
            writer.Write(noteContent);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(doc.Body))
        {
            string full = ResolveAssetFullPath(rel);
            string fileName = Path.GetFileName(full);
            if (File.Exists(full) && seen.Add(fileName))
            {
                zip.CreateEntryFromFile(full, $"assets/{fileName}", CompressionLevel.Optimal);
                assetCount++;
            }
        }

        // Also include inline image links `[图N](../assets/...)` if any asset wasn't matched above
        foreach (var link in AttachmentMarkdownHelper.ExtractLinks(doc.Body))
        {
            if (link.IsWebUrl || !link.Target.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                continue;
            string full = ResolveAssetFullPath(link.Target);
            string fileName = Path.GetFileName(full);
            if (File.Exists(full) && seen.Add(fileName))
            {
                zip.CreateEntryFromFile(full, $"assets/{fileName}", CompressionLevel.Optimal);
                assetCount++;
            }
        }

        return assetCount;
    }

    #region Checkpoint Snapshots & Bounded History

    public NoteSnapshotInfo CreateSnapshot(NoteDocument doc, string? label = null, int? maxPerNoteOverride = null)
    {
        Paths.EnsureCreated();
        string noteSnapDir = Path.Combine(Paths.SnapshotsDirectory, SanitizeId(doc.Id));
        Directory.CreateDirectory(noteSnapDir);

        string cleanLabel = SanitizeSnapshotLabel(label);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        string fileName = string.IsNullOrEmpty(cleanLabel) ? $"{stamp}.md" : $"{stamp}--{cleanLabel}.md";
        string fullPath = Path.Combine(noteSnapDir, fileName);

        string content = FrontMatterCodec.Serialize(doc);
        AtomicWriteText(fullPath, content);

        int maxKeep = Math.Clamp(maxPerNoteOverride ?? Config.Recovery.MaxSnapshotsPerNote, 1, 200);
        PruneSnapshotsForNote(noteSnapDir, maxKeep);

        var fi = new FileInfo(fullPath);
        return new NoteSnapshotInfo(fileName, fullPath, string.IsNullOrEmpty(cleanLabel) ? null : cleanLabel, fi.LastWriteTime, fi.Length);
    }

    public List<NoteSnapshotInfo> ListSnapshots(string noteId)
    {
        string noteSnapDir = Path.Combine(Paths.SnapshotsDirectory, SanitizeId(noteId));
        if (!Directory.Exists(noteSnapDir))
            return [];

        var list = new List<NoteSnapshotInfo>();
        foreach (var file in Directory.EnumerateFiles(noteSnapDir, "*.md", SearchOption.TopDirectoryOnly))
        {
            var fi = new FileInfo(file);
            string stem = Path.GetFileNameWithoutExtension(fi.Name);
            string? parsedLabel = null;
            int sep = stem.IndexOf("--", StringComparison.Ordinal);
            if (sep >= 0 && sep + 2 < stem.Length)
                parsedLabel = stem[(sep + 2)..];

            list.Add(new NoteSnapshotInfo(fi.Name, fi.FullName, parsedLabel, fi.LastWriteTime, fi.Length));
        }

        list.Sort((a, b) => string.CompareOrdinal(b.FileName, a.FileName));
        return list;
    }

    public string ReadSnapshotContent(string snapshotFullPath) => ReadAllTextShared(snapshotFullPath);

    public NoteDocument RestoreSnapshot(NoteDocument currentDoc, string snapshotFullPath)
    {
        if (!File.Exists(snapshotFullPath))
            throw new FileNotFoundException("指定的历史快照不存在。", snapshotFullPath);

        // Always preserve current version in recovery/ before rolling back (zero data loss)
        string currentSnapshot = FrontMatterCodec.Serialize(currentDoc);
        string backupFile = Path.Combine(Paths.RecoveryDirectory, $"{currentDoc.Id}-before-restore-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        AtomicWriteText(backupFile, currentSnapshot);

        string targetContent = ReadAllTextShared(snapshotFullPath);
        var restored = FrontMatterCodec.Parse(targetContent, currentDoc.FilePath);
        restored.Id = currentDoc.Id;
        restored.FilePath = currentDoc.FilePath;
        restored.UpdatedAt = DateTimeOffset.Now;
        restored.IsConflictFrozen = false;
        restored.ConflictExternalContent = null;
        restored.HasExternalUpdate = false;

        string serialized = FrontMatterCodec.Serialize(restored);
        WriteAndTrack(restored, serialized);
        return restored;
    }

    private static void PruneSnapshotsForNote(string noteSnapDir, int maxKeep)
    {
        var files = Directory.EnumerateFiles(noteSnapDir, "*.md", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
            .Skip(maxKeep)
            .ToList();

        foreach (var old in files)
        {
            try { File.Delete(old); } catch { }
        }
    }

    private static string SanitizeSnapshotLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return "";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var ch in label.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\' or ':')
                sb.Append('-');
            else if (char.IsWhiteSpace(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }

        string cleaned = sb.ToString().Trim('-', '_');
        return cleaned.Length > 36 ? cleaned[..36] : cleaned;
    }

    #endregion

    public int CleanupUnreferencedAssetsToRecovery()
    {
        Paths.EnsureCreated();
        var referencedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in new[] { Paths.NotesDirectory, Paths.ArchiveDirectory })
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
            {
                var raw = ReadAllTextShared(file);
                foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(raw))
                {
                    referencedNames.Add(Path.GetFileName(rel));
                }
            }
        }

        int moved = 0;
        foreach (var asset in Directory.EnumerateFiles(Paths.AssetsDirectory))
        {
            string fileName = Path.GetFileName(asset);
            if (fileName.StartsWith(".", StringComparison.Ordinal))
                continue;
            if (!referencedNames.Contains(fileName))
            {
                string dest = Path.Combine(Paths.RecoveryDirectory, $"orphan-{DateTime.Now:yyyyMMdd-HHmmss}-{fileName}");
                File.Move(asset, dest, overwrite: true);
                moved++;
            }
        }

        return moved;
    }

    public void ExportWorkspaceZip(string destinationZipPath)
    {
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);
        ZipFile.CreateFromDirectory(Paths.RootDirectory, destinationZipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
    }

    public List<NoteDocument> Search(IEnumerable<NoteDocument> notes, string? query, string? filterMode = null)
    {
        IEnumerable<NoteDocument> seq = notes;

        seq = filterMode switch
        {
            "actionable" => seq.Where(n => n.Status == NoteStatus.InProgress),
            "waiting" => seq.Where(n => n.Status is NoteStatus.WaitingAgent or NoteStatus.WaitingQuota or NoteStatus.Paused),
            "review" => seq.Where(n => n.Status == NoteStatus.WaitingReview),
            "drafts" => seq.Where(n => n.IsDraft),
            _ => seq
        };

        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            seq = seq.Where(n => terms.All(t =>
            {
                var stInfo = NoteStatusCodec.Resolve(n.StatusKey, Config.CustomStatuses);
                return ContainsIgnoreCase(n.Title, t)
                    || ContainsIgnoreCase(n.NextAction, t)
                    || ContainsIgnoreCase(n.BlockedBy, t)
                    || ContainsIgnoreCase(n.RemindNote, t)
                    || ContainsIgnoreCase(n.Project, t)
                    || ContainsIgnoreCase(stInfo.DisplayName, t)
                    || ContainsIgnoreCase(n.StatusKey, t)
                    || ContainsIgnoreCase(n.Body, t);
            }));
        }

        return seq.OrderByDescending(n => n.UpdatedAt).ToList();
    }

    public void StartWatching()
    {
        if (_watcher != null)
            return;

        Paths.EnsureCreated();
        _watcher = new FileSystemWatcher(Paths.NotesDirectory, "*.md")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        _watcher.Changed += (_, e) => ScheduleExternalCheck(e.FullPath);
        _watcher.Created += (_, e) => ScheduleExternalCheck(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            if (e.FullPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                ScheduleExternalCheck(e.FullPath);
        };
        _watcher.Deleted += (_, e) =>
        {
            if (!e.FullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                ExternalFileDeleted?.Invoke(this, e.FullPath);
        };
    }

    public void StopWatching()
    {
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private void ScheduleExternalCheck(string fullPath)
    {
        if (fullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return;

        if (_debounceTokens.TryRemove(fullPath, out var existing))
        {
            existing.Cancel();
            existing.Dispose();
        }

        var cts = new CancellationTokenSource();
        _debounceTokens[fullPath] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                if (!File.Exists(fullPath))
                    return;

                string raw = ReadAllTextShared(fullPath);
                string hash = FrontMatterCodec.ComputeSha256(raw);

                if (_recentSelfWrites.TryGetValue(fullPath, out var selfWrite)
                    && string.Equals(selfWrite.Sha256, hash, StringComparison.Ordinal)
                    && (DateTimeOffset.UtcNow - selfWrite.WrittenAt).TotalSeconds < 5)
                {
                    return;
                }

                ExternalFileChanged?.Invoke(this, fullPath);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Transient share violation during external save; next FS event will retry.
            }
        });
    }

    private void WriteAndTrack(NoteDocument doc, string content)
    {
        string hash = FrontMatterCodec.ComputeSha256(content);
        _recentSelfWrites[doc.FilePath] = (hash, DateTimeOffset.UtcNow);
        AtomicWriteText(doc.FilePath, content);

        var reparsed = FrontMatterCodec.Parse(content, doc.FilePath);
        doc.RawFrontMatterLines = reparsed.RawFrontMatterLines;
        doc.BaseSha256 = hash;
        doc.BaseRawContent = content;
    }

    private static void AtomicWriteText(string targetPath, string content)
    {
        string dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        string tmpPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

        using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(fs, Utf8NoBom))
        {
            writer.Write(content);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(targetPath))
            File.Replace(tmpPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        else
            File.Move(tmpPath, targetPath);
    }

    private bool TryMergeNonOverlapping(NoteDocument localDoc, string diskRaw, out NoteDocument merged)
    {
        merged = localDoc;
        if (string.IsNullOrEmpty(localDoc.BaseRawContent))
            return false;

        var baseDoc = FrontMatterCodec.Parse(localDoc.BaseRawContent, localDoc.FilePath);
        var diskDoc = FrontMatterCodec.Parse(diskRaw, localDoc.FilePath);

        bool localBodyChanged = !string.Equals(NormalizeEol(localDoc.Body), NormalizeEol(baseDoc.Body), StringComparison.Ordinal);
        bool diskBodyChanged = !string.Equals(NormalizeEol(diskDoc.Body), NormalizeEol(baseDoc.Body), StringComparison.Ordinal);

        // If BOTH sides modified the body, do NOT guess — freeze and let the user decide.
        if (localBodyChanged && diskBodyChanged)
            return false;

        // Check each scalar front-matter field for simultaneous conflicting edits.
        if (!TryMergeField(baseDoc.Project, localDoc.Project, diskDoc.Project, out var project)) return false;
        if (!TryMergeField(baseDoc.Title, localDoc.Title, diskDoc.Title, out var title)) return false;
        if (!TryMergeField(baseDoc.StatusKey, localDoc.StatusKey, diskDoc.StatusKey, out var statusKey)) return false;
        if (!TryMergeField(baseDoc.Assignee, localDoc.Assignee, diskDoc.Assignee, out var assignee)) return false;
        if (!TryMergeField(baseDoc.NextAction, localDoc.NextAction, diskDoc.NextAction, out var nextAction)) return false;
        if (!TryMergeField(baseDoc.BlockedBy, localDoc.BlockedBy, diskDoc.BlockedBy, out var blockedBy)) return false;
        if (!TryMergeField(baseDoc.RemindAt, localDoc.RemindAt, diskDoc.RemindAt, out var remindAt)) return false;
        if (!TryMergeField(baseDoc.RemindRepeat, localDoc.RemindRepeat, diskDoc.RemindRepeat, out var remindRepeat)) return false;
        if (!TryMergeField(baseDoc.RemindNote, localDoc.RemindNote, diskDoc.RemindNote, out var remindNote)) return false;

        // Clean merge succeeded: preserve disk's raw front-matter lines (in case external added unknown fields).
        diskDoc.Project = project;
        diskDoc.Title = title ?? diskDoc.Title;
        diskDoc.StatusKey = statusKey;
        diskDoc.Assignee = assignee;
        diskDoc.NextAction = nextAction;
        diskDoc.BlockedBy = blockedBy;
        diskDoc.RemindAt = remindAt;
        diskDoc.RemindRepeat = remindRepeat;
        diskDoc.RemindNote = remindNote;
        diskDoc.Body = localBodyChanged ? localDoc.Body : diskDoc.Body;
        diskDoc.Source = localDoc.Source;
        merged = diskDoc;
        return true;
    }

    private static bool TryMergeField<T>(T baseVal, T localVal, T diskVal, out T merged)
    {
        bool localChanged = !EqualityComparer<T>.Default.Equals(localVal, baseVal);
        bool diskChanged = !EqualityComparer<T>.Default.Equals(diskVal, baseVal);

        if (localChanged && diskChanged && !EqualityComparer<T>.Default.Equals(localVal, diskVal))
        {
            merged = localVal;
            return false;
        }

        merged = localChanged ? localVal : diskVal;
        return true;
    }

    private void WriteRecoveryBackup(string noteId, string tag, string content)
    {
        Paths.EnsureCreated();
        string file = Path.Combine(Paths.RecoveryDirectory, $"{noteId}-conflict-{tag}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        AtomicWriteText(file, content);
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string NormalizeEol(string s) => s.Replace("\r\n", "\n");

    private static bool ContainsIgnoreCase(string? haystack, string needle) =>
        !string.IsNullOrEmpty(haystack) && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static string SanitizeId(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "draft";

        var sb = new StringBuilder();
        foreach (var ch in input.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
                sb.Append(ch);
            else if (ch is ' ' or '-' or '_')
                sb.Append('-');
        }

        string cleaned = sb.ToString().Trim('-');
        while (cleaned.Contains("--", StringComparison.Ordinal))
            cleaned = cleaned.Replace("--", "-", StringComparison.Ordinal);

        return string.IsNullOrEmpty(cleaned) ? "note" : cleaned[..Math.Min(cleaned.Length, 24)];
    }

    public void Dispose()
    {
        StopWatching();
        foreach (var cts in _debounceTokens.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }
        _debounceTokens.Clear();
    }
}
