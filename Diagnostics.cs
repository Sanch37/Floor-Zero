using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using ProjectSettings = Godot.ProjectSettings;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;

namespace TrainingGround;

internal static partial class Diagnostics
{
    private const int Capacity = 64;
    private sealed record Fault(long Seconds, string Detail, int Count = 1);
    private static readonly List<Fault> Recent = new(Capacity);
    private static readonly long Start = Environment.TickCount64;
    private static bool _attached;

    // This event belongs to Floor Zero's logger, not the game's global log.
    // Do not open files, scan assemblies or query the game during startup.
    internal static void Attach()
    {
        if (_attached) return;
        Plugin.Log.LogCallback += Capture;
        _attached = true;
    }

    private static void Capture(LogLevel level, string text, int skip)
    {
        if (level is not (LogLevel.Warn or LogLevel.Error)) return;
        try
        {
            string detail = (level == LogLevel.Error ? "错误" : "警告") + "　" + Origin() + "　" + Category(text);
            lock (Recent)
            {
                long now = (Environment.TickCount64 - Start) / 1000;
                if (Recent.Count > 0 && Recent[^1].Detail == detail)
                    Recent[^1] = new(now, detail, Recent[^1].Count + 1);
                else
                {
                    if (Recent.Count == Capacity) Recent.RemoveAt(0);
                    Recent.Add(new(now, detail));
                }
            }
        }
        catch (Exception) { /* Diagnostics must never interrupt the logger. */ }
    }

    // Only retain method metadata from this DLL, never external stack frames,
    // source locations or the original message (which may contain a preset).
    private static string Origin()
    {
        var trace = new StackTrace(false);
        for (int i = 0; i < trace.FrameCount; i++)
        {
            var method = trace.GetFrame(i)?.GetMethod();
            if (method?.DeclaringType is not { } type || type == typeof(Diagnostics) ||
                type.Assembly != typeof(Diagnostics).Assembly) continue;
            return type.Name + "." + method.Name;
        }
        return "TrainingGround";
    }

    private static string Category(string message)
    {
        // Whitelist useful fault labels instead of trying to redact paths,
        // usernames, chat, seeds and arbitrary third-party exception strings.
        ReadOnlySpan<string> topics = [
            "换景", "背景", "换肤", "皮肤", "外观", "预览", "特效", "音效", "编队", "图鉴",
            "怪物", "遭遇", "支配", "难度", "牌组", "卡牌", "抽牌", "遗物", "药水", "特殊资源",
            "资源接口", "构筑", "开局", "开场", "预设", "快捷键", "设置", "菜单", "训练场"
        ];
        ReadOnlySpan<string> kinds = [
            "MissingMethodException", "MissingFieldException", "AmbiguousMatchException",
            "TypeLoadException", "FileNotFoundException", "UnauthorizedAccessException",
            "IOException", "NullReferenceException", "ObjectDisposedException", "IndexOutOfRangeException",
            "ArgumentOutOfRangeException", "ArgumentException", "InvalidCastException",
            "NotSupportedException", "InvalidOperationException", "JsonException", "TimeoutException"
        ];
        var head = message.AsSpan(0, Math.Min(160, message.Length));
        string category = "其他";
        foreach (var topic in topics)
            if (head.Contains(topic, StringComparison.Ordinal)) { category = topic; break; }
        foreach (var kind in kinds)
            if (head.Contains(kind, StringComparison.Ordinal)) return category + "　" + kind;
        return category;
    }

    internal static string Export()
    {
        string? version = null, game = null;
        try
        {
            version = ModManager.Mods.FirstOrDefault(m => m.assemblies?.Contains(typeof(Diagnostics).Assembly) == true)?.manifest?.version;
            game = NGame.GetGameVersion();
        }
        catch (Exception) { /* Missing version metadata does not prevent export. */ }
        try
        {
            var folder = ProjectSettings.GlobalizePath("user://TrainingGround/diagnostics");
            return Write(folder, version, game, Check());
        }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException(Lang.Text("无法写入诊断目录，请检查文件夹权限")); }
        catch (IOException) { throw new InvalidOperationException(Lang.Text("无法写入故障日志，请检查磁盘空间和目录权限")); }
        catch (Exception) { throw new InvalidOperationException(Lang.Text("故障日志导出失败，请稍后重试")); }
    }

    private static string Write(string folder, string? version, string? game, Integration[] checks)
    {
        static string Number(string? raw) =>
            Version.TryParse(raw?.TrimStart('v', 'V'), out var value) ? value.ToString() : Lang.Text("未知");
        var text = new StringBuilder();
        text.AppendLine(Lang.Fmt($"第零层 {Number(version)}　游戏 {Number(game)}"));
        text.AppendLine(Lang.Text("可选模组接口检测（程序集版本）"));
        foreach (var item in checks)
            text.AppendLine(item.Summary + (item.Loaded ? "　" + Number(item.Version) : ""));
        text.AppendLine().AppendLine(Lang.Text("本次启动后的第零层警告和错误（最近 64 组，相邻重复项合并）"));
        lock (Recent)
        {
            if (Recent.Count == 0) text.AppendLine(Lang.Text("暂无记录"));
            foreach (var fault in Recent)
            {
                // Category matching runs on the logger's original text. Translate
                // only the fixed severity and category at export time.
                var parts = fault.Detail.Split('　');
                parts[0] = Lang.Text(parts[0]);
                parts[2] = Lang.Text(parts[2]);
                text.AppendLine($"+{fault.Seconds}s　{string.Join("　", parts)}" + (fault.Count > 1 ? $"　×{fault.Count}" : ""));
            }
        }
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"FloorZero-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.txt");
        using var output = new FileStream(file, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(output, new UTF8Encoding(true));
        writer.Write(text);
        return file;
    }
}
