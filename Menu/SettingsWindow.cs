using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static class SettingsWindow
{
    private static CanvasLayer? _layer;
    private static MenuModal? _modal;
    internal static bool Opened => _layer is { } layer && GodotObject.IsInstanceValid(layer) && !layer.IsQueuedForDeletion();

    internal static void Close()
    {
        _modal?.Close();
        _modal = null;
        if (Opened) { _layer!.Hide(); _layer.QueueFree(); }
        _layer = null;
    }

    internal static void Open()
    {
        if (Opened || Arena.Busy || Arena.Active || NGame.Instance?.MainMenu is not { } menu) return;
        try
        {
            PatchSetup.EnsureInput();
            var layer = new CanvasLayer { Name = "FloorZeroPreferences", Layer = 250, ProcessMode = Node.ProcessModeEnum.Always };
            menu.AddChild(layer);
            _layer = layer;
            layer.TreeExiting += () =>
            {
                if (_layer != layer) return;
                _layer = null;
                _modal?.Close();
                _modal = null;
            };
            var shade = new ColorRect { Theme = ArenaStyle.CreateTheme(), Color = new Color("00070dce"),
                MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false };
            layer.AddChild(shade);
            shade.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            var first = Build(shade);
            _modal = MenuModal.Open(menu, shade, first);
        }
        catch (Exception e)
        {
            Close();
            Plugin.Log.Error("无法打开训练设置 " + e.GetBaseException().Message);
        }
    }

    private static Control Build(Control shade)
    {
        var draft = TrainingPreferences.Read();
        var redraw = new List<Action>();
        var panel = Place(shade, new Panel(), 0, 0, 1110, 792);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        void Fit()
        {
            panel.Scale = Vector2.One * Math.Min(1, Math.Min(shade.Size.X / panel.Size.X, shade.Size.Y / panel.Size.Y));
            panel.Position = (shade.Size - panel.Scale * panel.Size) * .5f;
        }
        shade.Resized += Fit;
        Fit();
        Text(panel, Lang.Text("第零层"), 46, 22, 550, 58, 34, Gold);
        Text(panel, Lang.Text("训练设置"), 48, 79, 410, 39, 23, Aqua);
        Place(panel, new ColorRect { Color = new Color("54747d77") }, 551, 122, 2, 500);
        var status = Text(panel, "", 46, 627, 1018, 66, 18, Aqua);
        status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        void Refresh()
        {
            foreach (var action in redraw) action();
            status.Text = draft.Enabled ? Lang.Text("设置将在下次进入第零层时生效，训练中改动的开关也会保留。") :
                Lang.Text("记忆已关闭。保存后将恢复默认偏好，训练预设和开场构筑不受影响。");
        }
        void Change(Action change)
        {
            draft.Enabled = true;
            change();
            Refresh();
        }
        Button ButtonAt(string id, string text, int x, int y, int w, int h, Action click, bool accent = false)
        {
            var b = Place(panel, new Button { Name = id, Text = text, ClipText = true,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand }, x, y, w, h);
            ArenaStyle.StyleButton(b, accent, w, h);
            b.Pressed += () =>
            {
                if (!Opened || !b.IsVisibleInTree()) return;
                try { click(); }
                catch (Exception e)
                {
                    Plugin.Log.Warn("训练设置操作失败 " + e.GetBaseException().Message);
                    status.Text = e is InvalidOperationException ? e.Message : Lang.Text("操作失败，请检查用户目录");
                }
            };
            return b;
        }
        Button Toggle(string id, string title, int x, int y, int width, Func<bool> get, Action click)
        {
            var b = ButtonAt(id, title, x, y, width, 50, () =>
            {
                if (id == "Remember") { click(); Refresh(); }
                else Change(click);
            });
            redraw.Add(() => { ArenaStyle.TickBox(b, title, get()); b.AddThemeFontSizeOverride("font_size", 20); });
            return b;
        }
        void Speeds(string label, string id, int y, double[] values, Func<double> get, Action<double> set)
        {
            Text(panel, label, 48, y, 158, 46, 20, Cream);
            for (int i = 0; i < values.Length; i++)
            {
                double speed = values[i];
                var b = ButtonAt(id + i, speed.ToString("0.##", CultureInfo.InvariantCulture) + "×",
                    524 - (values.Length - i) * 68, y, 65, 45, () => Change(() => set(speed)));
                b.AddThemeFontSizeOverride("font_size", 17);
                redraw.Add(() => {
                    bool active = get() == speed;
                    b.AddThemeColorOverride("font_color", active ? Gold : Cream);
                    b.AddThemeStyleboxOverride("normal", active ? Box("235655", "d4b368", 9, 2) : Box("142e39", "507480"));
                });
            }
        }
        var remember = Toggle("Remember", Lang.Text("记住设置"), 747, 32, 320, () => draft.Enabled, () => draft.Enabled = !draft.Enabled);
        Toggle("HeroLock", Lang.Text("角色锁血"), 31, 126, 244, () => draft.LockHero, () => draft.LockHero = !draft.LockHero);
        Toggle("EnemyLock", Lang.Text("怪物锁血"), 278, 126, 244, () => draft.LockEnemies, () => draft.LockEnemies = !draft.LockEnemies);
        Toggle("Top", Lang.Text("不休陀螺模式"), 31, 184, 491, () => draft.Top, () => draft.Top = !draft.Top);
        Speeds(Lang.Text("战斗倍速"), "Battle", 246, [.25, .5, 1, 2], () => draft.BattleRate, v => draft.BattleRate = (float)v);
        Text(panel, Lang.Text("动作预览"), 48, 304, 470, 44, 23, Aqua);
        Toggle("Sound", Lang.Text("音效"), 31, 351, 244, () => draft.PreviewSound, () => draft.PreviewSound = !draft.PreviewSound);
        Toggle("Effects", Lang.Text("特效"), 278, 351, 244, () => draft.PreviewVisuals, () => draft.PreviewVisuals = !draft.PreviewVisuals);
        Speeds(Lang.Text("预览倍速"), "Preview", 418, [.1, .25, .5, 1, 2], () => draft.PreviewRate, v => draft.PreviewRate = v);
        Text(panel, Lang.Text("固定种子"), 48, 484, 467, 40, 23, Aqua);
        var seed = Place(panel, new LineEdit { Name = "FixedSeed", Text = draft.FixedSeed ?? "",
            ClearButtonEnabled = true, PlaceholderText = Lang.Text("留空随机，或输入 1–12 位字母和数字") }, 47, 535, 472, 53);
        seed.AddThemeFontSizeOverride("font_size", 19);
        seed.AddThemeStyleboxOverride("normal", Box("091923", "436573"));
        seed.AddThemeStyleboxOverride("focus", Box("091923", "e2be72"));
        seed.TextChanged += _ => Change(() => { });

        Text(panel, Lang.Text("战场显示"), 593, 79, 460, 39, 23, Aqua);
        string[] parts = [Lang.Text("伤害数字"), Lang.Text("意图"), Lang.Text("血条"), Lang.Text("状态图标"), Lang.Text("战斗粒子")];
        for (int i = 0; i < parts.Length; i++)
        {
            int mask = 1 << i;
            Toggle("Show" + i, parts[i], 575 + 247 * (i % 2), 126 + 58 * (i / 2), 244,
                () => (draft.HiddenParts & mask) == 0, () => draft.HiddenParts ^= mask);
        }
        Text(panel, Lang.Text("模组兼容性"), 593, 304, 466, 44, 23, Aqua);
        var report = Text(panel, Diagnostics.Report(), 593, 348, 472, 163, 18, Cream);
        report.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        report.TooltipText = report.Text;
        report.MouseFilter = Control.MouseFilterEnum.Pass;
        ButtonAt("Check", Lang.Text("重新检测"), 590, 535, 128, 52, () => report.TooltipText = report.Text = Diagnostics.Report());
        string? logPath = null;
        var copyPath = ButtonAt("CopyPath", Lang.Text("复制路径"), 928, 535, 137, 52, () =>
        {
            if (logPath == null) return;
            DisplayServer.ClipboardSet(logPath);
            status.Text = Lang.Text("日志路径已复制");
        });
        copyPath.Disabled = true;
        ButtonAt("Export", Lang.Text("导出故障日志"), 728, 535, 190, 52, () =>
        {
            copyPath.Disabled = true;
            logPath = Diagnostics.Export();
            status.Text = Lang.Text("日志已导出 ") + System.IO.Path.GetFileName(logPath);
            copyPath.Disabled = false;
        }, true);
        ButtonAt("Reset", Lang.Text("恢复默认"), 46, 702, 173, 52, () =>
        {
            draft = new();
            seed.Text = "";
            Refresh();
        });
        ButtonAt("Cancel", Lang.Text("取消"), 703, 702, 155, 52, Close);
        ButtonAt("Save", Lang.Text("保存设置"), 865, 702, 200, 52, () =>
        {
            if (draft.Enabled && !string.IsNullOrWhiteSpace(seed.Text) && !TrainingSeed.Valid(seed.Text))
            {
                status.Text = Lang.Text("种子只能包含 1–12 位英文字母或数字");
                seed.GrabFocus();
                return;
            }
            draft.FixedSeed = TrainingSeed.Normalize(seed.Text);
            TrainingPreferences.Store(draft);
            Close();
        }, true);
        Refresh();
        return remember;
    }
}
