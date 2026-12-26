using System;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.addons.mega_text;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

// Use the same scene, fonts and automatic sizing as the game's NHoverTipSet.
// Training dialogs have their own CanvasLayer, above the normal tips container.
internal static class TrainingTips
{
    private static Control? _owner;
    private static Control? _tip;
    private static ulong _showAt;
    private static string _original = "";
    private static (string Title, string Language)? _missing;
    private static bool _fallback;

    internal static void Attach(Control button)
    {
        button.MouseEntered += () =>
        {
            Clear();
            if (_fallback || !Arena.Active || !button.IsVisibleInTree()) return;
            _owner = button;
            _showAt = Time.GetTicksMsec() + 310;
            Capture(button);
        };
        button.MouseExited += Leave;
        button.TreeExiting += Leave;
        if (button is Button clickable) clickable.ButtonDown += Leave;
        else button.GuiInput += e => { if (e is InputEventMouseButton { Pressed: true }) Leave(); };

        void Leave()
        {
            if (ReferenceEquals(button, _owner)) Clear();
        }
    }

    // Suppress Godot's generic tooltip only while our own tip owns this hover.
    private static void Capture(Control button)
    {
        if (string.IsNullOrEmpty(button.TooltipText)) return;
        _original = button.TooltipText;
        button.TooltipText = "";
    }

    private static string Description(string label) => Lang.Source(label) switch
    {
        "工具栏" => Lang.Text("移入展开训练工具。移出后自动收起。"),
        "指定一次" => Lang.Text("只替换下一次行动，执行后恢复怪物自己的行动顺序。"),
        "锁定重复" => Lang.Text("让怪物反复使用这一招，直到恢复自主行动。"),
        "加入循环" => Lang.Text("把这招添加到循环末尾。可以重复加入同一招，点击步骤即可删除。"),
        "开始循环" => Lang.Text("按选好的顺序行动，执行最后一步后从头开始。"),
        "暂停行动" => Lang.Text("让这只怪物跳过行动，其他怪物照常行动。"),
        "恢复自主" => Lang.Text("移除这只怪物的行动指令，交回原版逻辑。"),
        "清空草稿" => Lang.Text("清除编辑中的步骤，已开始的循环仍会继续。"),
        "下一只" => Lang.Text("切换到场上下一只怪物。"),
        "设定计数" => Lang.Text("修改遗物当前的计数，达到触发条件时由遗物正常结算。"),
        "丢弃" => Lang.Text("移除这件遗物。已经触发的效果不会回退。"),
        "设定金币" => Lang.Text("把当前持有的金币改为输入值，可以设为零。"),
        "设定楼层" => Lang.Text("调整训练中的总楼层，地图、幕数和难度保持不变。"),
        "抽牌" => Lang.Text("抽取指定数量的牌，手牌上限和禁抽效果仍然有效。"),
        "恢复生命" => Lang.Text("按输入值治疗，最多恢复至生命上限。"),
        "失去生命" => Lang.Text("无视格挡失去生命。关闭角色锁血时可能致死。"),
        "设定能量" or "设定资源" => Lang.Text("将当前数量改为输入值。"),
        "镜头回正" => Lang.Text("恢复这个房间原有的缩放和位置。双击鼠标中键也可回正。"),
        "全部显示" => Lang.Text("重新显示全部五类战斗元素，不改变镜头位置。"),
        "保存为新预设" => Lang.Text("保存本次构筑、对手和难度，不会覆盖已有预设。"),
        "载入" => Lang.Text("按这份预设重新进入战斗，恢复生命并发放起手牌。"),
        "移除附魔" => Lang.Text("移除选中卡牌的附魔，战斗中对应的副本也会同步。"),
        "应用附魔" or "更新附魔" or "替换附魔" => Lang.Text("将选择的附魔和数值应用到这一张牌及其本场副本。"),
        "返回战斗" => Lang.Text("关闭面板，回到当前战斗。"),
        _ => ""
    };

    internal static void Tick()
    {
        if (_owner is not { } button) return;
        if (!GodotObject.IsInstanceValid(button) || !button.IsVisibleInTree() || button.IsQueuedForDeletion() ||
            (Hud.IsAncestorOf(button) && Blocked && !Presentation.Capturing))
        {
            Clear();
            return;
        }
        Capture(button);
        if (Time.GetTicksMsec() < _showAt) return;
        try
        {
            if (_tip == null)
            {
                var title = button is Button bttn ? bttn.Text.Trim() : "";
                if (_original.Length == 0 && _missing == (title, Lang.Code)) return;
                var text = _original.Length > 0 ? _original : Description(title);
                if (text.Length == 0) { _missing = (title, Lang.Code); return; }
                _tip = PreloadManager.Cache.GetScene("res://scenes/ui/hover_tip.tscn").Instantiate<Control>();
                Root.AddChild(_tip);
                _tip.MouseFilter = Control.MouseFilterEnum.Ignore;
                foreach (var child in _tip.FindChildren("*", "Control", true, false))
                    if (child is Control c) c.MouseFilter = Control.MouseFilterEnum.Ignore;
                var heading = _tip.GetNode<MegaLabel>("%Title");
                if (title.Length < 2 || title.Length > 18) heading.Hide();
                else heading.SetTextAutoSize(title);
                _tip.GetNode<TextureRect>("%Icon").Hide();
                var body = _tip.GetNode<MegaRichTextLabel>("%Description");
                body.AutowrapMode = TextServer.AutowrapMode.WordSmart;
                body.Text = text.Replace("[", "[lb]");
                _tip.ResetSize();
            }
            var transform = Root.GetGlobalTransformWithCanvas().AffineInverse() * button.GetGlobalTransformWithCanvas();
            Vector2 a = transform.Origin, b = transform * button.Size;
            var size = _tip.Size;
            float x = b.X + size.X + 18 <= Root.Size.X ? b.X + 8 : a.X - size.X - 8;
            _tip.Position = new Vector2(Math.Clamp(x, 6, Math.Max(6, Root.Size.X - size.X - 6)),
                Math.Clamp(a.Y, 6, Math.Max(6, Root.Size.Y - size.Y - 6)));
        }
        catch (Exception e)
        {
            Clear();
            _fallback = true;
            Plugin.Log.Warn("原版说明框不可用，沿用普通说明 " + e.Message);
        }
    }

    internal static void Clear()
    {
        if (GodotObject.IsInstanceValid(_owner) && string.IsNullOrEmpty(_owner!.TooltipText))
            _owner.TooltipText = _original;
        if (GodotObject.IsInstanceValid(_tip)) { _tip!.Hide(); _tip.QueueFree(); }
        _tip = null;
        _owner = null;
        _original = "";
        _missing = null;
    }
}
