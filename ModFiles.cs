using System;
using System.IO;
using Godot;

namespace FloorZero;

internal static class ModFiles
{
    // Resolve user:// only when a Floor Zero feature needs persistent data.
    private static readonly Lazy<string> Location = new(() =>
    {
        var root = ProjectSettings.GlobalizePath("user://FloorZero");
        try { ImportLegacy(root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Plugin.Log.Warn("迁移旧版设置未完成，下次启动重试 " + e.GetType().Name);
        }
        return root;
    });

    internal static string Root => Location.Value;
    internal static string InRoot(string file) => Path.Combine(Root, file);

    // Copy only known settings and named presets. Never restore a deliberately
    // deleted preset on a later launch, or replace files in an existing profile.
    internal static void ImportLegacy(string root)
    {
        var marker = Path.Combine(root, ".legacy-imported");
        var old = Path.Combine(Path.GetDirectoryName(root)!, "TrainingGround");
        if (File.Exists(marker) || !IsFolder(old)) return;
        Directory.CreateDirectory(root);
        if (!IsFolder(root)) return;

        foreach (var name in new[] { "start.json", "build-a.json", "build-b.json",
            "preferences.json", "hide-key.txt", "monsters.txt" })
            CopyMissing(Path.Combine(old, name), root);

        var from = Path.Combine(old, "presets");
        if (IsFolder(from))
        {
            var to = Path.Combine(root, "presets");
            Directory.CreateDirectory(to);
            if (!IsFolder(to)) return;
            foreach (var file in Directory.EnumerateFiles(from, "*.json"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _))
                    CopyMissing(file, to);
        }
        using var completed = File.Open(marker, FileMode.CreateNew, System.IO.FileAccess.Write);
    }

    private static bool IsFolder(string path) => Directory.Exists(path)
        && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static void CopyMissing(string file, string targetFolder)
    {
        if (!File.Exists(file) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return;
        var target = Path.Combine(targetFolder, Path.GetFileName(file));
        if (!File.Exists(target)) File.Copy(file, target);
    }
}
