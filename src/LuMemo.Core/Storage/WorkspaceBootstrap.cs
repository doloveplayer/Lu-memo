using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LuMemo.Core.Storage;

public sealed class WorkspaceBootstrapConfig
{
    [JsonPropertyName("workspace_path")]
    public string? WorkspacePath { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "custom";

    [JsonPropertyName("override_portable_for_dir")]
    public string? OverridePortableForDir { get; set; }
}

/// <summary>
/// Resolves and persists the user's selected workspace directory across upgrades
/// while preserving zero-footprint portable mode (WorkNotes\ next to the executable).
/// Shared between LuMemo.App (desktop) and LuMemo.Cli.
/// </summary>
public static class WorkspaceBootstrap
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string GetBootstrapFilePath(string? bootstrapDirOverride = null)
    {
        string dir = !string.IsNullOrWhiteSpace(bootstrapDirOverride)
            ? bootstrapDirOverride
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuMemo");
        return Path.Combine(dir, "bootstrap.json");
    }

    public static string GetPortableWorkspacePath(string? baseDir = null)
    {
        string root = !string.IsNullOrWhiteSpace(baseDir) ? baseDir : AppContext.BaseDirectory;
        return Path.Combine(root, "WorkNotes");
    }

    public static bool IsPortableWorkspacePath(string? workspacePath, string? baseDir = null)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
            return false;

        string normalized = Path.GetFullPath(workspacePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string portable = Path.GetFullPath(GetPortableWorkspacePath(baseDir)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normalized, portable, StringComparison.OrdinalIgnoreCase);
    }

    public static string GetDefaultCustomWorkspacePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LuMemo");

    public static WorkspaceBootstrapConfig? LoadConfig(string? bootstrapDirOverride = null)
    {
        string path = GetBootstrapFilePath(bootstrapDirOverride);
        if (!File.Exists(path))
            return null;

        try
        {
            string raw = File.ReadAllText(path, Utf8NoBom);
            return JsonSerializer.Deserialize<WorkspaceBootstrapConfig>(raw, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Attempts to resolve an already-configured workspace without prompting the first-run wizard.
    /// Returns false only on a clean first run (no CLI/env override, no portable WorkNotes\, no valid saved pointer).
    /// </summary>
    public static bool TryResolveExistingWorkspace(
        string? cliOverride,
        out string resolvedPath,
        out bool isPortable,
        string? envOverride = null,
        string? baseDir = null,
        string? bootstrapDirOverride = null)
    {
        isPortable = false;

        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            resolvedPath = Path.GetFullPath(cliOverride);
            return true;
        }

        string? envPath = envOverride ?? Environment.GetEnvironmentVariable("LUMEMO_WORKSPACE");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            resolvedPath = Path.GetFullPath(envPath);
            return true;
        }

        string effectiveBaseDir = Path.GetFullPath(!string.IsNullOrWhiteSpace(baseDir) ? baseDir : AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string portableDir = GetPortableWorkspacePath(effectiveBaseDir);
        var saved = LoadConfig(bootstrapDirOverride);

        bool portableOverridden = saved != null
            && string.Equals(saved.Mode, "custom", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(saved.OverridePortableForDir)
            && string.Equals(
                Path.GetFullPath(saved.OverridePortableForDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                effectiveBaseDir,
                StringComparison.OrdinalIgnoreCase);

        if (!portableOverridden && Directory.Exists(portableDir))
        {
            resolvedPath = Path.GetFullPath(portableDir);
            isPortable = true;
            return true;
        }

        if (saved != null && !string.IsNullOrWhiteSpace(saved.WorkspacePath) && Directory.Exists(saved.WorkspacePath))
        {
            resolvedPath = Path.GetFullPath(saved.WorkspacePath);
            isPortable = string.Equals(saved.Mode, "portable", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        resolvedPath = "";
        return false;
    }

    public static void SaveSelection(
        string workspacePath,
        bool isPortable,
        string? baseDir = null,
        string? bootstrapDirOverride = null)
    {
        string fullWorkspace = Path.GetFullPath(workspacePath);
        Directory.CreateDirectory(fullWorkspace);

        string effectiveBaseDir = Path.GetFullPath(!string.IsNullOrWhiteSpace(baseDir) ? baseDir : AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string portableDir = Path.GetFullPath(GetPortableWorkspacePath(effectiveBaseDir));

        string filePath = GetBootstrapFilePath(bootstrapDirOverride);

        if (isPortable && string.Equals(fullWorkspace.TrimEnd('\\'), portableDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            // True portable mode: if a prior override existed for this exact exe dir, clear it cleanly
            var existing = LoadConfig(bootstrapDirOverride);
            if (existing != null && string.Equals(
                existing.OverridePortableForDir?.TrimEnd('\\'),
                effectiveBaseDir,
                StringComparison.OrdinalIgnoreCase))
            {
                existing.Mode = "portable";
                existing.WorkspacePath = fullWorkspace;
                existing.OverridePortableForDir = null;
                WriteJsonAtomic(filePath, existing);
            }
            return;
        }

        var cfg = new WorkspaceBootstrapConfig
        {
            WorkspacePath = fullWorkspace,
            Mode = isPortable ? "portable" : "custom",
            OverridePortableForDir = (!isPortable && Directory.Exists(portableDir)) ? effectiveBaseDir : null
        };
        WriteJsonAtomic(filePath, cfg);
    }

    private static void WriteJsonAtomic(string targetPath, WorkspaceBootstrapConfig cfg)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        string json = JsonSerializer.Serialize(cfg, JsonOptions);
        string tmp = $"{targetPath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, targetPath, overwrite: true);
    }
}
