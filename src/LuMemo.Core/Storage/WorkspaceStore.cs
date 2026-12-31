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
    public const string DraftsFolderName = "草稿";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ConcurrentDictionary<string, (string Sha256, DateTimeOffset WrittenAt)> _recentSelfWrites =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentSelfDeletes =
        new(StringComparer.OrdinalIgnoreCase);

    private FileSystemWatcher? _watcher;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounceTokens =
        new(StringComparer.OrdinalIgnoreCase);

    public WorkspaceStore(string rootDirectory, bool? createStarterNotes = null)
    {
        Paths = new WorkspacePaths(rootDirectory);
        Paths.EnsureCreated();
        Config = LoadOrCreateConfig(createStarterNotes);
        EnsureGroupDirectoriesCreated();
        MigrateFlatNotesToGroupDirectories();
        MigrateLegacyRootAssetsToGroupFolders();
    }

    public WorkspacePaths Paths { get; }
    public WorkspaceConfig Config { get; private set; }

    public event EventHandler<string>? ExternalFileChanged;
    public event EventHandler<string>? ExternalFileDeleted;

    public WorkspaceConfig LoadOrCreateConfig() => LoadOrCreateConfig(null);

    private WorkspaceConfig LoadOrCreateConfig(bool? starterNoteRequested)
    {
        if (File.Exists(Paths.ConfigFilePath))
        {
            // Existing configs, including legacy and damaged ones, mark an initialized workspace.
            starterNoteRequested = null;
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
                // Preserve the broken file in recovery.
                var backup = Path.Combine(Paths.RecoveryDirectory, $"config-corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(Paths.ConfigFilePath, backup, overwrite: true);
            }
        }

        Config = new WorkspaceConfig { StarterNoteRequested = starterNoteRequested };
        SaveConfig();
        if (starterNoteRequested == true &&
            !Directory.EnumerateFiles(Paths.NotesDirectory, "*.md", SearchOption.AllDirectories).Any() &&
            !Directory.EnumerateFiles(Paths.ArchiveDirectory, "*.md", SearchOption.AllDirectories).Any())
        {
            const string welcomeBody = "随手记一条自由草稿，点击上方工具栏可随时调整字号/颜色、添加 **○ 待办**、**⊞ 表格** 或按 `Ctrl+Alt+A` **内置截图与标注**。\n\n- [ ] 试试双击标题重命名，或点右上角 `—` 折叠为状态胶囊\n- [ ] 点击右上角「草稿 ▾ → 管理项目」按需创建自己的分组目录\n- [ ] 右键屏幕边缘收纳条或托盘图标，可切换主题、快捷键与工作区目录";
            CreateNoteWithBody("欢迎使用 Lu-memo", null, welcomeBody);
        }
        return Config;
    }

    public void SaveConfig()
    {
        Paths.EnsureCreated();
        var json = JsonSerializer.Serialize(Config, JsonOptions);
        AtomicWriteText(Paths.ConfigFilePath, json);
        EnsureGroupDirectoriesCreated();
    }

    public string ResolveGroupFolderName(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return DraftsFolderName;

        var proj = Config.Projects.FirstOrDefault(p => p.Id.Equals(projectId, StringComparison.OrdinalIgnoreCase));
        if (proj != null)
        {
            string baseFolder = SanitizePathSegment(proj.Name, SanitizePathSegment(proj.Id, "项目", 40), 40);
            if (baseFolder.Equals(DraftsFolderName, StringComparison.OrdinalIgnoreCase))
                baseFolder = $"{baseFolder}-{SanitizePathSegment(proj.Id, "p", 16)}";

            bool collides = Config.Projects.Any(other =>
                !ReferenceEquals(other, proj) &&
                !other.Id.Equals(proj.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    SanitizePathSegment(other.Name, SanitizePathSegment(other.Id, "项目", 40), 40),
                    baseFolder,
                    StringComparison.OrdinalIgnoreCase));

            return collides ? $"{baseFolder}-{SanitizePathSegment(proj.Id, "p", 16)}" : baseFolder;
        }

        string fallback = SanitizePathSegment(projectId, "项目", 40);
        return fallback.Equals(DraftsFolderName, StringComparison.OrdinalIgnoreCase)
            ? $"{fallback}-project"
            : fallback;
    }

    public string GetNotesDirectoryForProject(string? projectId)
    {
        string dir = Path.Combine(Paths.NotesDirectory, ResolveGroupFolderName(projectId));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetArchiveDirectoryForProject(string? projectId)
    {
        string dir = Path.Combine(Paths.ArchiveDirectory, ResolveGroupFolderName(projectId));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void EnsureGroupDirectoriesCreated()
    {
        Paths.EnsureCreated();
        Directory.CreateDirectory(Path.Combine(Paths.NotesDirectory, DraftsFolderName));
        foreach (var proj in Config.Projects)
        {
            if (!proj.Archived)
                Directory.CreateDirectory(Path.Combine(Paths.NotesDirectory, ResolveGroupFolderName(proj.Id)));
        }
    }

    public string? InferProjectIdFromDirectory(string filePath)
    {
        if (!IsPathUnderDirectory(filePath, Paths.NotesDirectory))
            return null;

        string relative = Path.GetRelativePath(Paths.NotesDirectory, Path.GetFullPath(filePath));
        int sep = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (sep <= 0)
            return null;

        string folder = relative[..sep].Trim();
        if (folder.Equals(DraftsFolderName, StringComparison.OrdinalIgnoreCase) ||
            folder.Equals("drafts", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var matched = Config.Projects.FirstOrDefault(p =>
            ResolveGroupFolderName(p.Id).Equals(folder, StringComparison.OrdinalIgnoreCase)
            || p.Name.Equals(folder, StringComparison.OrdinalIgnoreCase)
            || p.Id.Equals(folder, StringComparison.OrdinalIgnoreCase));

        return matched != null ? matched.Id : folder;
    }

    public Dictionary<string, string> RenameProjectDirectory(ProjectConfig project, string newName)
    {
        var movedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(project.Name, trimmed, StringComparison.Ordinal))
            return movedMap;

        string oldFolder = ResolveGroupFolderName(project.Id);
        project.Name = trimmed;
        string newFolder = ResolveGroupFolderName(project.Id);

        SaveConfig();

        if (string.Equals(oldFolder, newFolder, StringComparison.OrdinalIgnoreCase))
            return movedMap;

        MoveMarkdownDirectoryContents(
            Path.Combine(Paths.NotesDirectory, oldFolder),
            Path.Combine(Paths.NotesDirectory, newFolder),
            trackWatcherSelfOps: true,
            movedMap);

        MoveMarkdownDirectoryContents(
            Path.Combine(Paths.ArchiveDirectory, oldFolder),
            Path.Combine(Paths.ArchiveDirectory, newFolder),
            trackWatcherSelfOps: false,
            movedMap: null);

        return movedMap;
    }

    /// <summary>
    /// Removes a project group from config and safely relocates all its active & archived notes
    /// (along with co-located screenshots) back into Drafts (草稿) so zero user data is ever lost.
    /// </summary>
    public Dictionary<string, string> DeleteProject(ProjectConfig project)
    {
        var movedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string oldFolder = ResolveGroupFolderName(project.Id);

        Config.Projects.RemoveAll(p => p.Id.Equals(project.Id, StringComparison.OrdinalIgnoreCase));
        SaveConfig();

        // Relocate active notes of this project back to Drafts (project: null)
        foreach (var note in LoadAllActiveNotes())
        {
            if (!string.Equals(note.Project, project.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            string oldPath = note.FilePath;
            note.Project = null;
            var outcome = SaveNote(note, updateTimestamp: false);
            if (!string.Equals(oldPath, outcome.Document.FilePath, StringComparison.OrdinalIgnoreCase))
                movedMap[oldPath] = outcome.Document.FilePath;
        }

        // Relocate archived notes of this project back to archive/草稿/
        foreach (var arch in LoadArchivedNotes())
        {
            if (!string.Equals(arch.Project, project.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            string oldArchPath = arch.FilePath;
            string oldArchDir = Path.GetDirectoryName(Path.GetFullPath(oldArchPath))!;
            string draftsArchDir = GetArchiveDirectoryForProject(null);

            arch.Project = null;
            string serialized = FrontMatterCodec.Serialize(arch);
            string destPath = Path.Combine(draftsArchDir, Path.GetFileName(oldArchPath));
            int suffix = 1;
            while (File.Exists(destPath) && !string.Equals(destPath, oldArchPath, StringComparison.OrdinalIgnoreCase))
                destPath = Path.Combine(draftsArchDir, $"{Path.GetFileNameWithoutExtension(oldArchPath)}-{suffix++}.md");

            RelocateReferencedAssets(arch.Body, oldArchPath, oldArchDir, draftsArchDir);
            AtomicWriteText(destPath, serialized);
            if (!string.Equals(oldArchPath, destPath, StringComparison.OrdinalIgnoreCase) && File.Exists(oldArchPath))
                try { File.Delete(oldArchPath); } catch { }
        }

        // Clean up empty old project folders (never delete if user placed extra custom files inside)
        foreach (var dir in new[] { Path.Combine(Paths.NotesDirectory, oldFolder), Path.Combine(Paths.ArchiveDirectory, oldFolder) })
        {
            try
            {
                string subAssets = Path.Combine(dir, "assets");
                if (Directory.Exists(subAssets) && !Directory.EnumerateFileSystemEntries(subAssets).Any())
                    Directory.Delete(subAssets, recursive: false);
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch { }
        }

        return movedMap;
    }

    public List<NoteDocument> LoadAllActiveNotes()
    {
        Paths.EnsureCreated();
        var results = new List<NoteDocument>();
        foreach (var file in Directory.EnumerateFiles(Paths.NotesDirectory, "*.md", SearchOption.AllDirectories))
        {
            try
            {
                var parsed = LoadNote(file);
                if (parsed != null)
                    results.Add(parsed);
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
        var doc = FrontMatterCodec.Parse(raw, filePath);

        // If an external tool/Agent dropped a note without explicit `project:` into a group folder, infer group from folder name
        if (!HasExplicitProjectField(doc) && IsPathUnderDirectory(filePath, Paths.NotesDirectory))
            doc.Project = InferProjectIdFromDirectory(filePath);

        return doc;
    }

    public NoteDocument CreateNote(string title, string? projectId = null, bool withCheckpointSkeleton = false)
    {
        string body = withCheckpointSkeleton
            ? "- [ ] \n\n| 事项 | 进度 | 备注 |\n| --- | --- | --- |\n|  |  |  |"
            : "";
        return CreateNoteWithBody(title, projectId, body);
    }

    private NoteDocument CreateNoteWithBody(string title, string? projectId, string body)
    {
        EnsureGroupDirectoriesCreated();
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "快速草稿" : title.Trim();
        string slug = SanitizeId(cleanTitle);
        string targetDir = GetNotesDirectoryForProject(projectId);
        string uniqueId = $"{slug}-{DateTime.Now:yyyyMMdd-HHmmss}";
        string filePath = Path.Combine(targetDir, $"{uniqueId}.md");
        int counter = 1;
        while (File.Exists(filePath) || NoteFileNameExistsAnywhere($"{uniqueId}.md"))
        {
            uniqueId = $"{slug}-{DateTime.Now:yyyyMMdd-HHmmss}-{counter++}";
            filePath = Path.Combine(targetDir, $"{uniqueId}.md");
        }

        var doc = new NoteDocument
        {
            SchemaVersion = 1,
            Id = uniqueId,
            Project = string.IsNullOrWhiteSpace(projectId) ? null : projectId,
            Title = cleanTitle,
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
    /// Automatically relocates active notes across group directories when Project changes.
    /// </summary>
    public SaveOutcome SaveNote(NoteDocument doc, bool updateTimestamp = true)
    {
        EnsureGroupDirectoriesCreated();
        if (string.IsNullOrWhiteSpace(doc.FilePath))
            doc.FilePath = Path.Combine(GetNotesDirectoryForProject(doc.Project), $"{doc.Id}.md");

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
                    WriteAndRelocateIfNeeded(mergedDoc, mergedText);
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
        WriteAndRelocateIfNeeded(doc, serialized);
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
        WriteAndRelocateIfNeeded(doc, serialized);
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

    public string GetAssetsDirectoryForProject(string? projectId)
    {
        string dir = Path.Combine(GetNotesDirectoryForProject(projectId), "assets");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string SaveImageBytes(byte[] pngBytes, string? projectId = null, string extension = ".png")
    {
        string assetsDir = GetAssetsDirectoryForProject(projectId);
        string hashHex = Convert.ToHexString(SHA256.HashData(pngBytes))[..6].ToLowerInvariant();
        string fileName = $"{DateTime.Now:yyyyMMdd-HHmmss}-{hashHex}{extension}";
        string destPath = Path.Combine(assetsDir, fileName);

        int suffix = 1;
        while (File.Exists(destPath))
        {
            fileName = $"{DateTime.Now:yyyyMMdd-HHmmss}-{hashHex}-{suffix++}{extension}";
            destPath = Path.Combine(assetsDir, fileName);
        }

        string tmpPath = $"{destPath}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(tmpPath, pngBytes);
        File.Move(tmpPath, destPath, overwrite: true);

        // Co-located inside notes/<group>/assets/<file> -> clean self-contained ./assets/<file>
        return $"./assets/{fileName}";
    }

    public string ResolveAssetFullPath(string relativePath, string? noteFilePath = null)
    {
        string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Trim();
        if (Path.IsPathRooted(normalized))
            return Path.GetFullPath(normalized);

        if (!string.IsNullOrWhiteSpace(noteFilePath))
        {
            string? noteDir = Path.GetDirectoryName(Path.GetFullPath(noteFilePath));
            if (!string.IsNullOrEmpty(noteDir))
            {
                string fromNote = Path.GetFullPath(Path.Combine(noteDir, normalized));
                if (File.Exists(fromNote))
                    return fromNote;
            }
        }

        string fromNotesRoot = Path.GetFullPath(Path.Combine(Paths.NotesDirectory, normalized));
        if (File.Exists(fromNotesRoot))
            return fromNotesRoot;

        string fromWorkspaceRoot = Path.GetFullPath(Path.Combine(Paths.RootDirectory, normalized));
        if (File.Exists(fromWorkspaceRoot))
            return fromWorkspaceRoot;

        // Fallback: check legacy workspace root assets/ or sibling group assets/ by filename
        if (normalized.Contains($"assets{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("assets", StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(normalized);
            if (!string.IsNullOrEmpty(fileName))
            {
                string rootAsset = Path.Combine(Paths.AssetsDirectory, fileName);
                if (File.Exists(rootAsset))
                    return rootAsset;

                if (!string.IsNullOrWhiteSpace(noteFilePath))
                {
                    string? noteDir = Path.GetDirectoryName(Path.GetFullPath(noteFilePath));
                    if (!string.IsNullOrEmpty(noteDir))
                    {
                        string localAsset = Path.Combine(noteDir, "assets", fileName);
                        if (File.Exists(localAsset))
                            return localAsset;
                    }
                }

                return rootAsset;
            }
        }

        return fromNotesRoot;
    }

    public void ArchiveNote(NoteDocument doc)
    {
        Paths.EnsureCreated();
        if (!File.Exists(doc.FilePath))
            return;

        string oldPath = doc.FilePath;
        string oldDir = Path.GetDirectoryName(Path.GetFullPath(oldPath))!;
        string targetDir = GetArchiveDirectoryForProject(doc.Project);
        string dest = Path.Combine(targetDir, Path.GetFileName(oldPath));
        RelocateReferencedAssets(doc.Body, oldPath, oldDir, targetDir);
        MarkSelfDelete(oldPath);
        File.Move(oldPath, dest, overwrite: true);
        doc.FilePath = dest;
    }

    public List<NoteDocument> LoadArchivedNotes()
    {
        Paths.EnsureCreated();
        var results = new List<NoteDocument>();
        foreach (var file in Directory.EnumerateFiles(Paths.ArchiveDirectory, "*.md", SearchOption.AllDirectories))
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
        EnsureGroupDirectoriesCreated();
        if (!File.Exists(archivedDoc.FilePath))
            return null;

        string oldPath = archivedDoc.FilePath;
        string oldDir = Path.GetDirectoryName(Path.GetFullPath(oldPath))!;
        string fileName = Path.GetFileName(oldPath);
        string targetDir = GetNotesDirectoryForProject(archivedDoc.Project);
        string dest = Path.Combine(targetDir, fileName);
        if (File.Exists(dest))
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            dest = Path.Combine(targetDir, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        }

        string raw = ReadAllTextShared(oldPath);
        RelocateReferencedAssets(archivedDoc.Body, oldPath, oldDir, targetDir);
        string upgraded = UpgradeLegacyAssetLinks(raw);
        if (!string.Equals(raw, upgraded, StringComparison.Ordinal))
        {
            AtomicWriteText(dest, upgraded);
            File.Delete(oldPath);
        }
        else
        {
            File.Move(oldPath, dest, overwrite: false);
        }

        return LoadNote(dest);
    }

    public void DeleteNoteToRecovery(NoteDocument doc)
    {
        Paths.EnsureCreated();
        if (!File.Exists(doc.FilePath))
            return;

        string oldPath = doc.FilePath;
        string name = $"{doc.Id}-deleted-{DateTime.Now:yyyyMMdd-HHmmss}.md";
        string dest = Path.Combine(Paths.RecoveryDirectory, name);
        MarkSelfDelete(oldPath);
        File.Move(oldPath, dest, overwrite: true);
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
        EnsureGroupDirectoriesCreated();
        if (!File.Exists(recoveryFilePath))
            return null;

        var parsed = LoadNote(recoveryFilePath);
        if (parsed == null)
            return null;

        string targetDir = GetNotesDirectoryForProject(parsed.Project);
        string targetId = string.IsNullOrWhiteSpace(parsed.Id) ? SanitizeId(parsed.Title) : parsed.Id;
        string dest = Path.Combine(targetDir, $"{targetId}.md");
        int suffix = 1;
        while (File.Exists(dest) || NoteFileNameExistsAnywhere($"{Path.GetFileName(dest)}"))
        {
            string uniqueId = $"{targetId}-restored-{suffix++}";
            dest = Path.Combine(targetDir, $"{uniqueId}.md");
            parsed.Id = uniqueId;
        }

        parsed.FilePath = dest;
        // If legacy assets live in root assets/, copy them into the restored note's group assets/ folder before normalizing links
        CopyMissingRootAssetsToGroupFolder(parsed.Body, targetDir);
        parsed.Body = UpgradeLegacyAssetLinks(parsed.Body);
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

        string groupFolder = ResolveGroupFolderName(doc.Project);
        string noteFileName = !string.IsNullOrWhiteSpace(doc.FilePath)
            ? Path.GetFileName(doc.FilePath)
            : $"{doc.Id}.md";
        string exportContent = noteContent
            .Replace("](../../assets/", "](./assets/", StringComparison.Ordinal)
            .Replace("](../assets/", "](./assets/", StringComparison.Ordinal);
        var noteEntry = zip.CreateEntry($"notes/{groupFolder}/{noteFileName}", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(noteEntry.Open(), Utf8NoBom))
            writer.Write(exportContent);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(doc.Body))
        {
            string full = ResolveAssetFullPath(rel, doc.FilePath);
            string fileName = Path.GetFileName(full);
            if (File.Exists(full) && seen.Add(fileName))
            {
                zip.CreateEntryFromFile(full, $"notes/{groupFolder}/assets/{fileName}", CompressionLevel.Optimal);
                assetCount++;
            }
        }

        // Also include inline image links `[图N](./assets/...)` if any asset wasn't matched above
        foreach (var link in AttachmentMarkdownHelper.ExtractLinks(doc.Body))
        {
            if (link.IsWebUrl || !link.Target.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                continue;
            string full = ResolveAssetFullPath(link.Target, doc.FilePath);
            string fileName = Path.GetFileName(full);
            if (File.Exists(full) && seen.Add(fileName))
            {
                zip.CreateEntryFromFile(full, $"notes/{groupFolder}/assets/{fileName}", CompressionLevel.Optimal);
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
        WriteAndRelocateIfNeeded(restored, serialized);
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
        var referencedFullPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in new[] { Paths.NotesDirectory, Paths.ArchiveDirectory })
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories))
            {
                var raw = ReadAllTextShared(file);
                foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(raw))
                {
                    string resolved = ResolveAssetFullPath(rel, file);
                    if (!string.IsNullOrEmpty(resolved))
                        referencedFullPaths.Add(Path.GetFullPath(resolved));
                }

                foreach (var link in AttachmentMarkdownHelper.ExtractLinks(raw))
                {
                    if (!link.IsWebUrl && link.Target.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        string resolved = ResolveAssetFullPath(link.Target, file);
                        if (!string.IsNullOrEmpty(resolved))
                            referencedFullPaths.Add(Path.GetFullPath(resolved));
                    }
                }
            }
        }

        var candidateAssetDirs = new List<string>();
        if (Directory.Exists(Paths.AssetsDirectory))
            candidateAssetDirs.Add(Paths.AssetsDirectory);

        foreach (var root in new[] { Paths.NotesDirectory, Paths.ArchiveDirectory })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var subAssets in Directory.EnumerateDirectories(root, "assets", SearchOption.AllDirectories))
                candidateAssetDirs.Add(subAssets);
        }

        int moved = 0;
        foreach (var assetDir in candidateAssetDirs)
        {
            foreach (var asset in Directory.EnumerateFiles(assetDir))
            {
                string fileName = Path.GetFileName(asset);
                if (fileName.StartsWith(".", StringComparison.Ordinal) || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!referencedFullPaths.Contains(Path.GetFullPath(asset)))
                {
                    string dest = Path.Combine(Paths.RecoveryDirectory, $"orphan-{DateTime.Now:yyyyMMdd-HHmmss}-{fileName}");
                    int suffix = 1;
                    while (File.Exists(dest))
                        dest = Path.Combine(Paths.RecoveryDirectory, $"orphan-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix++}-{fileName}");
                    File.Move(asset, dest, overwrite: false);
                    moved++;
                }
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
            "actionable" => seq.Where(n => NoteStatusCodec.TryParseBuiltIn(n.StatusKey, out var st) && st == NoteStatus.InProgress),
            "waiting" => seq.Where(n => NoteStatusCodec.TryParseBuiltIn(n.StatusKey, out var st) && st is NoteStatus.WaitingAgent or NoteStatus.WaitingQuota or NoteStatus.Paused),
            "review" => seq.Where(n => NoteStatusCodec.TryParseBuiltIn(n.StatusKey, out var st) && st == NoteStatus.WaitingReview),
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
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.DirectoryName,
            IncludeSubdirectories = true,
            EnableRaisingEvents = true
        };

        _watcher.Changed += (_, e) => ScheduleExternalCheck(e.FullPath);
        _watcher.Created += (_, e) => ScheduleExternalCheck(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            if (e.OldFullPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                && !e.OldFullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(e.OldFullPath, e.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                // Debounced check prevents false deletion during Windows File.Replace atomic writes
                ScheduleExternalDeleteCheck(e.OldFullPath);
            }
            if (e.FullPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                ScheduleExternalCheck(e.FullPath);
        };
        _watcher.Deleted += (_, e) =>
        {
            if (!e.FullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                ScheduleExternalDeleteCheck(e.FullPath);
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

    private void ScheduleExternalDeleteCheck(string fullPath)
    {
        if (fullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || IsRecentSelfDelete(fullPath))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250).ConfigureAwait(false);
                // Windows File.Replace emits transient Renamed/Deleted events while atomically replacing targetPath.
                // If the file still exists on disk after the debounce window, it was replaced, NOT deleted.
                if (File.Exists(fullPath) || IsRecentSelfDelete(fullPath))
                    return;

                ExternalFileDeleted?.Invoke(this, fullPath);
            }
            catch { }
        });
    }

    private void MigrateLegacyRootAssetsToGroupFolders()
    {
        if (!Directory.Exists(Paths.AssetsDirectory))
            return;

        var migratedRootFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in new[] { Paths.NotesDirectory, Paths.ArchiveDirectory })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var mdFile in Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).ToList())
            {
                try
                {
                    string raw = ReadAllTextShared(mdFile);
                    if (!raw.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string noteDir = Path.GetDirectoryName(Path.GetFullPath(mdFile))!;
                    string groupAssetsDir = Path.Combine(noteDir, "assets");
                    string updated = raw;
                    bool changed = false;

                    var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(raw))
                        candidates.Add(rel);
                    foreach (var link in AttachmentMarkdownHelper.ExtractLinks(raw))
                    {
                        if (!link.IsWebUrl && link.Target.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                            candidates.Add(link.Target);
                    }

                    foreach (var rel in candidates)
                    {
                        if (!rel.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string fileName = Path.GetFileName(rel.Replace('/', Path.DirectorySeparatorChar));
                        if (string.IsNullOrEmpty(fileName))
                            continue;

                        string rootSrc = Path.Combine(Paths.AssetsDirectory, fileName);
                        string groupDest = Path.Combine(groupAssetsDir, fileName);
                        if (File.Exists(rootSrc))
                        {
                            Directory.CreateDirectory(groupAssetsDir);
                            if (!File.Exists(groupDest))
                                File.Copy(rootSrc, groupDest, overwrite: false);
                            migratedRootFiles.Add(rootSrc);
                            if (!string.Equals(rel, $"./assets/{fileName}", StringComparison.Ordinal))
                            {
                                updated = updated.Replace($"]({rel})", $"](./assets/{fileName})", StringComparison.Ordinal);
                                changed = true;
                            }
                        }
                        else if (File.Exists(groupDest) && !string.Equals(rel, $"./assets/{fileName}", StringComparison.Ordinal))
                        {
                            updated = updated.Replace($"]({rel})", $"](./assets/{fileName})", StringComparison.Ordinal);
                            changed = true;
                        }
                    }

                    if (changed && !string.Equals(updated, raw, StringComparison.Ordinal))
                        AtomicWriteText(mdFile, updated);
                }
                catch { }
            }
        }

        // Remove migrated legacy copies from root assets/ only when no note still references them via ../assets/
        foreach (var rootFile in migratedRootFiles)
        {
            try
            {
                string fname = Path.GetFileName(rootFile);
                bool stillReferencedAtRoot = false;
                foreach (var root in new[] { Paths.NotesDirectory, Paths.ArchiveDirectory })
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (var mdFile in Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories))
                    {
                        string raw = ReadAllTextShared(mdFile);
                        if (raw.Contains($"../assets/{fname}", StringComparison.OrdinalIgnoreCase))
                        {
                            stillReferencedAtRoot = true;
                            break;
                        }
                    }
                    if (stillReferencedAtRoot) break;
                }

                if (!stillReferencedAtRoot && File.Exists(rootFile))
                    File.Delete(rootFile);
            }
            catch { }
        }
    }

    private void RelocateReferencedAssets(string markdownBody, string movingNotePath, string oldDir, string newDir)
    {
        if (string.Equals(
                Path.GetFullPath(oldDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(newDir).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string oldAssetsDir = Path.Combine(oldDir, "assets");
        if (!Directory.Exists(oldAssetsDir))
            return;

        var referencedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(markdownBody))
        {
            if (rel.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                referencedNames.Add(Path.GetFileName(rel.Replace('/', Path.DirectorySeparatorChar)));
        }
        foreach (var link in AttachmentMarkdownHelper.ExtractLinks(markdownBody))
        {
            if (!link.IsWebUrl && link.Target.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                referencedNames.Add(Path.GetFileName(link.Target.Replace('/', Path.DirectorySeparatorChar)));
        }

        if (referencedNames.Count == 0)
            return;

        // Check whether any sibling note in oldDir still references each asset
        var siblingReferenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sibling in Directory.EnumerateFiles(oldDir, "*.md", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFullPath(sibling), Path.GetFullPath(movingNotePath), StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                string raw = ReadAllTextShared(sibling);
                foreach (var name in referencedNames)
                {
                    if (raw.Contains(name, StringComparison.OrdinalIgnoreCase))
                        siblingReferenced.Add(name);
                }
            }
            catch { }
        }

        string newAssetsDir = Path.Combine(newDir, "assets");
        foreach (var name in referencedNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            string src = Path.Combine(oldAssetsDir, name);
            if (!File.Exists(src)) continue;

            Directory.CreateDirectory(newAssetsDir);
            string dest = Path.Combine(newAssetsDir, name);
            bool shared = siblingReferenced.Contains(name);

            try
            {
                if (!File.Exists(dest))
                {
                    if (shared)
                        File.Copy(src, dest, overwrite: false);
                    else
                        File.Move(src, dest, overwrite: false);
                }
                else if (!shared)
                {
                    File.Delete(src);
                }
            }
            catch { }
        }

        try
        {
            if (Directory.Exists(oldAssetsDir) && !Directory.EnumerateFileSystemEntries(oldAssetsDir).Any())
                Directory.Delete(oldAssetsDir, recursive: false);
        }
        catch { }
    }

    private void MigrateFlatNotesToGroupDirectories()
    {
        if (!Directory.Exists(Paths.NotesDirectory))
            return;

        foreach (var flatFile in Directory.EnumerateFiles(Paths.NotesDirectory, "*.md", SearchOption.TopDirectoryOnly).ToList())
        {
            try
            {
                string raw = ReadAllTextShared(flatFile);
                var doc = FrontMatterCodec.Parse(raw, flatFile);
                string targetDir = GetNotesDirectoryForProject(doc.Project);
                string fileName = Path.GetFileName(flatFile);
                string destPath = Path.Combine(targetDir, fileName);

                int suffix = 1;
                while (File.Exists(destPath))
                {
                    string stem = Path.GetFileNameWithoutExtension(fileName);
                    destPath = Path.Combine(targetDir, $"{stem}-{suffix++}.md");
                }

                string upgraded = UpgradeLegacyAssetLinks(raw);
                if (!string.Equals(raw, upgraded, StringComparison.Ordinal))
                {
                    AtomicWriteText(destPath, upgraded);
                    File.Delete(flatFile);
                }
                else
                {
                    File.Move(flatFile, destPath, overwrite: false);
                }
            }
            catch
            {
                // Leave file untouched if transiently locked; retry on next launch.
            }
        }
    }

    private void MoveMarkdownDirectoryContents(
        string oldDir,
        string newDir,
        bool trackWatcherSelfOps,
        Dictionary<string, string>? movedMap)
    {
        if (!Directory.Exists(oldDir))
            return;

        Directory.CreateDirectory(newDir);
        foreach (var srcFile in Directory.EnumerateFiles(oldDir, "*.md", SearchOption.TopDirectoryOnly).ToList())
        {
            string fileName = Path.GetFileName(srcFile);
            string destFile = Path.Combine(newDir, fileName);
            int suffix = 1;
            while (File.Exists(destFile))
            {
                string stem = Path.GetFileNameWithoutExtension(fileName);
                destFile = Path.Combine(newDir, $"{stem}-{suffix++}.md");
            }

            if (trackWatcherSelfOps)
            {
                string raw = ReadAllTextShared(srcFile);
                _recentSelfWrites[destFile] = (FrontMatterCodec.ComputeSha256(raw), DateTimeOffset.UtcNow);
                MarkSelfDelete(srcFile);
            }

            File.Move(srcFile, destFile, overwrite: false);
            movedMap?[srcFile] = destFile;
        }

        // Also relocate co-located group assets/ directory seamlessly
        string oldAssets = Path.Combine(oldDir, "assets");
        if (Directory.Exists(oldAssets))
        {
            string newAssets = Path.Combine(newDir, "assets");
            Directory.CreateDirectory(newAssets);
            foreach (var assetFile in Directory.EnumerateFiles(oldAssets, "*", SearchOption.TopDirectoryOnly).ToList())
            {
                string destAsset = Path.Combine(newAssets, Path.GetFileName(assetFile));
                try
                {
                    if (!File.Exists(destAsset))
                        File.Move(assetFile, destAsset, overwrite: false);
                }
                catch { }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(oldAssets).Any())
                    Directory.Delete(oldAssets, recursive: false);
            }
            catch { }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(oldDir).Any())
                Directory.Delete(oldDir, recursive: false);
        }
        catch { }
    }

    private void WriteAndRelocateIfNeeded(NoteDocument doc, string content)
    {
        if (IsPathUnderDirectory(doc.FilePath, Paths.NotesDirectory))
        {
            string desiredDir = Path.GetFullPath(GetNotesDirectoryForProject(doc.Project));
            string currentDir = Path.GetFullPath(Path.GetDirectoryName(doc.FilePath)!);

            if (!string.Equals(
                    currentDir.TrimEnd(Path.DirectorySeparatorChar),
                    desiredDir.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                string oldPath = doc.FilePath;
                string fileName = Path.GetFileName(oldPath);
                string newPath = Path.Combine(desiredDir, fileName);
                int suffix = 1;
                while (File.Exists(newPath) && !string.Equals(newPath, oldPath, StringComparison.OrdinalIgnoreCase))
                {
                    string stem = Path.GetFileNameWithoutExtension(fileName);
                    newPath = Path.Combine(desiredDir, $"{stem}-{suffix++}.md");
                }

                doc.FilePath = newPath;
                RelocateReferencedAssets(doc.Body, oldPath, currentDir, desiredDir);
                WriteAndTrack(doc, content);

                if (File.Exists(oldPath) && !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                {
                    MarkSelfDelete(oldPath);
                    try { File.Delete(oldPath); } catch { }
                }
                return;
            }
        }

        WriteAndTrack(doc, content);
    }

    private void MarkSelfDelete(string path) =>
        _recentSelfDeletes[Path.GetFullPath(path)] = DateTimeOffset.UtcNow;

    private bool IsRecentSelfDelete(string path)
    {
        string full = Path.GetFullPath(path);
        return _recentSelfDeletes.TryGetValue(full, out var ts)
               && (DateTimeOffset.UtcNow - ts).TotalSeconds < 5;
    }

    private bool NoteFileNameExistsAnywhere(string fileName) =>
        Directory.EnumerateFiles(Paths.NotesDirectory, fileName, SearchOption.AllDirectories).Any();

    private static bool HasExplicitProjectField(NoteDocument doc)
    {
        foreach (var line in doc.RawFrontMatterLines)
        {
            if (string.IsNullOrEmpty(line) || char.IsWhiteSpace(line[0]) || line[0] == '#')
                continue;
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("project", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsPathUnderDirectory(string filePath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string fullFile = Path.GetFullPath(filePath);
        string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
        return fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    public static string UpgradeLegacyAssetLinks(string content)
    {
        if (string.IsNullOrEmpty(content))
            return content;

        string result = content;
        if (result.Contains("](../../assets/", StringComparison.Ordinal))
            result = result.Replace("](../../assets/", "](./assets/", StringComparison.Ordinal);
        if (result.Contains("](../assets/", StringComparison.Ordinal))
            result = result.Replace("](../assets/", "](./assets/", StringComparison.Ordinal);
        return result;
    }

    private void CopyMissingRootAssetsToGroupFolder(string markdownBody, string targetNoteDir)
    {
        if (string.IsNullOrEmpty(markdownBody) || !Directory.Exists(Paths.AssetsDirectory))
            return;

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in AttachmentMarkdownHelper.ExtractImagePaths(markdownBody))
            if (rel.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                candidates.Add(Path.GetFileName(rel.Replace('/', Path.DirectorySeparatorChar)));
        foreach (var link in AttachmentMarkdownHelper.ExtractLinks(markdownBody))
            if (!link.IsWebUrl && link.Target.Contains("assets/", StringComparison.OrdinalIgnoreCase))
                candidates.Add(Path.GetFileName(link.Target.Replace('/', Path.DirectorySeparatorChar)));

        string targetAssetsDir = Path.Combine(targetNoteDir, "assets");
        foreach (var fileName in candidates)
        {
            if (string.IsNullOrEmpty(fileName)) continue;
            string rootSrc = Path.Combine(Paths.AssetsDirectory, fileName);
            string dest = Path.Combine(targetAssetsDir, fileName);
            if (File.Exists(rootSrc) && !File.Exists(dest))
            {
                try
                {
                    Directory.CreateDirectory(targetAssetsDir);
                    File.Copy(rootSrc, dest, overwrite: false);
                }
                catch { }
            }
        }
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

    public static string SanitizePathSegment(string? input, string fallback = "note", int maxLength = 36)
    {
        if (string.IsNullOrWhiteSpace(input))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var ch in input.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\' or ':' or '#' or '[' or ']' or '"' or '\'' or '`')
                sb.Append('-');
            else if (char.IsWhiteSpace(ch))
                sb.Append('-');
            else if (char.IsControl(ch))
                continue;
            else
                sb.Append(ch);
        }

        string cleaned = sb.ToString().Trim('-', '.', ' ');
        while (cleaned.Contains("--", StringComparison.Ordinal))
            cleaned = cleaned.Replace("--", "-", StringComparison.Ordinal);

        if (string.IsNullOrEmpty(cleaned) || ReservedWindowsNames.Contains(cleaned))
            return fallback;

        return cleaned.Length > maxLength ? cleaned[..maxLength].TrimEnd('-', '.', ' ') : cleaned;
    }

    private static string SanitizeId(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "draft";

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var ch in input.Trim())
        {
            if (char.IsAsciiLetter(ch))
                sb.Append(char.ToLowerInvariant(ch));
            else if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
            else if (ch is ' ' or '-' or '_')
                sb.Append('-');
            else if (Array.IndexOf(invalid, ch) < 0 && ch is not (':' or '#' or '[' or ']' or '"' or '\'' or '`' or '/'))
                continue;
        }

        string cleaned = sb.ToString().Trim('-', '.');
        while (cleaned.Contains("--", StringComparison.Ordinal))
            cleaned = cleaned.Replace("--", "-", StringComparison.Ordinal);

        if (string.IsNullOrEmpty(cleaned) || ReservedWindowsNames.Contains(cleaned))
            return "note";

        return cleaned.Length > 28 ? cleaned[..28].TrimEnd('-', '.') : cleaned;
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
