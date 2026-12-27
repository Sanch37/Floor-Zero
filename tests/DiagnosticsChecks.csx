// Standalone offline test. Arguments: game data directory, compiled mod DLL,
// Skin Changer DLL, BaseLib DLL, RitsuLib runtime DLL. No Godot UI or profiles.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

static class DiagnosticTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static void CheckProfileImport(Assembly assembly)
    {
        var import = assembly.GetType("FloorZero.ModFiles", true)!.GetMethod("ImportLegacy",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var temp = Directory.CreateTempSubdirectory("FloorZeroImport-");
        try
        {
            var old = Path.Combine(temp.FullName, "TrainingGround");
            var root = Path.Combine(temp.FullName, "FloorZero");
            void Migrate() => import.Invoke(null, [root]);
            Migrate();
            Check(!Directory.Exists(root), "no profile writes on a clean install");
            Directory.CreateDirectory(Path.Combine(old, "presets"));
            Directory.CreateDirectory(root);
            string[] names = ["start.json", "build-a.json", "build-b.json", "preferences.json",
                "hide-key.txt", "monsters.txt", Path.Combine("presets", Guid.NewGuid().ToString("N") + ".json")];
            foreach (var name in names) File.WriteAllText(Path.Combine(old, name), name);
            File.WriteAllText(Path.Combine(root, "preferences.json"), "existing");
            File.WriteAllText(Path.Combine(old, "presets", "unrelated.json"), "unrelated");
            File.WriteAllText(Path.Combine(old, "start.json.tmp"), "partial");
            Migrate();
            Check(names.All(name => File.ReadAllText(Path.Combine(old, name)) == name &&
                File.ReadAllText(Path.Combine(root, name)) == (name == "preferences.json" ? "existing" : name)),
                "legacy settings copied without changing either original or newer settings");
            Check(!File.Exists(Path.Combine(root, "start.json.tmp")) &&
                !File.Exists(Path.Combine(root, "presets", "unrelated.json")), "skip temporary and unrelated files");
            var preset = Path.Combine(root, names[^1]);
            File.Delete(preset);
            Migrate();
            Check(!File.Exists(preset), "deleted presets stay deleted");
        }
        finally { temp.Delete(recursive: true); }
    }

    public static int Main(string[] args)
    {
        var loader = AssemblyLoadContext.Default;
        loader.Resolving += (context, name) =>
        {
            var path = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        var diagnostics = loader.LoadFromAssemblyPath(args[1]).GetType("FloorZero.Diagnostics", true)!;
        CheckProfileImport(diagnostics.Assembly);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        object? Call(string name, params object?[] values) =>
            diagnostics.GetMethod(name, flags)!.Invoke(null, values);
        string Report() => (string)Call("Report")!;
        Check(Report().Split('\n').Count(line => line.Contains("未加载")) == 3, "no optional mod loaded by probing");
        (string, Func<Assembly, bool>)[] broken = [
            ("kept", _ => true), ("missing", _ => false), ("changed", _ => throw new TypeLoadException())
        ];
        var probe = Call("Probe", "Fixture", typeof(DiagnosticTests).Assembly, broken)!;
        var unavailable = (string[])probe.GetType().GetProperty("Unavailable")!.GetValue(probe)!;
        Check(unavailable.SequenceEqual(["missing", "changed"]), "an incompatible API only affects its own feature");
        foreach (string path in args.Skip(2)) loader.LoadFromAssemblyPath(path);
        string status = Report();
        Console.WriteLine(status);
        Check(status.Split('\n').Count(line => line.Contains("接口正常")) == 3, "all local interfaces match");
        var checks = Call("Check");
        var capture = diagnostics.GetMethod("Capture", flags)!;
        void Log(string level, string text) => capture.Invoke(null,
            [Enum.Parse(capture.GetParameters()[0].ParameterType, level), text, 0]);
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string Export() => (string)Call("Write", folder, "1.2.3", "v0.115.0", checks)!;
        try
        {
            Log("Info", "训练预设 SECRET");
            string first = Export();
            Check(File.ReadAllText(first).Contains("暂无记录"), "info messages excluded");
            for (int i = 0; i < 66; i++)
                Log(i % 2 == 0 ? "Warn" : "Error", @"[FloorZero] 训练场 C:\Users\SECRET\save seed=123456789");
            for (int i = 0; i < 3; i++)
                Log("Warn", "外观失败 System.InvalidOperationException: SECRET\nSteam ID 123456789");
            string second = Export();
            var lines = File.ReadAllLines(second);
            Check(first != second && File.ReadAllText(first).Contains("暂无记录"), "repeat export preserves earlier file");
            Check(lines.Count(s => s.StartsWith('+')) == 64, "bounded recent faults");
            Check(lines[^1].Contains("InvalidOperationException") && lines[^1].Contains("×3"), "safe type and repeat count");
            Check(!lines.Any(s => s.Contains("SECRET") || s.Contains("123456789") || s.Contains("Users")),
                "no paths, identifying text or seed");
            return 0;
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                foreach (string path in Directory.GetFiles(folder, "FloorZero-*.txt")) File.Delete(path);
                Directory.Delete(folder);
            }
        }
    }
}
