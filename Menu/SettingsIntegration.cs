using System;
using System.Linq;
using System.Reflection;

namespace TrainingGround;

// Optional RitsuLib page. The same settings remain reachable from the
// right-click opening setup even without a settings framework.
internal static class SettingsIntegration
{
    private static bool _registered;

    internal static void Register()
    {
        if (_registered) return;
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                a.GetName().Name == "STS2-RitsuLib.Settings");
            if (assembly == null) return;
            Type Api(string name) => assembly.GetType("STS2RitsuLib.Settings.ModSettings" + name, true)!;
            var registry = Api("Registry");
            var text = Api("Text");
            var builder = Api("PageBuilder");
            var section = Api("SectionBuilder");
            var resolve = text.GetMethod("Dynamic", [typeof(Func<string>)])!;
            object Label(Func<string> caption) => resolve.Invoke(null, [caption])!;
            var page = Activator.CreateInstance(builder, ["TrainingGround", "preferences"])!;
            builder.GetMethod("WithModDisplayName", [text])!.Invoke(page, [Label(() => Lang.Text("第零层"))]);
            builder.GetMethod("WithTitle", [text])!.Invoke(page, [Label(() => Lang.Text("训练设置"))]);
            var add = section.GetMethods().Single(m => m.Name == "AddButton" &&
                m.GetParameters() is [_, _, _, var action, _, _] && action.ParameterType == typeof(Action));
            void Configure(object host)
            {
                section.GetMethod("WithTitle", [text])!.Invoke(host, [Label(() => Lang.Text("第零层"))]);
                add.Invoke(host, ["preferences", Label(() => Lang.Text("训练偏好与兼容性")), Label(() => Lang.Text("打开设置")),
                    (Action)SettingsWindow.Open, Type.Missing, Label(() => Lang.Text("设置训练开关和固定种子，查看模组兼容性或导出故障日志。"))]);
            }
            builder.GetMethod("AddSection", [typeof(string), typeof(Action<>).MakeGenericType(section)])!
                .Invoke(page, ["training", (Action<object>)Configure]);
            registry.GetMethod("Register", [Api("Page")])!.Invoke(null, [builder.GetMethod("Build")!.Invoke(page, null)]);
            _registered = true;
        }
        catch (Exception error)
        {
            Plugin.Log.Warn("模组配置入口不可用，请右键第零层打开训练设置 " + error.GetBaseException().Message);
        }
    }
}
