using System;
using Godot;
using MegaCrit.Sts2.Core.Models.Dread;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;

namespace TrainingGround;

// Only the live run owns these controls. Skin Changer can rebuild the portrait's
// image without replacing the clickable control that contains it.
internal static class ArenaInput
{
    private static NClickableControl? _portrait, _boss;
    private static Polygon2D? _arrow, _bossArrow;
    private static DominionModel? _displayed;
    private static NCreature? _pressed;
    private static Vector2 _start;
    private static bool _choosing;

    private static bool Choosing => NCombatRoom.Instance?.Ui?.Hand is { InCardPlay: true } or { IsInCardSelection: true }
        || NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection == true;

    internal static bool Tick(bool visible)
    {
        var top = NRun.Instance?.GlobalUi?.TopBar;
        var portrait = top?.PortraitTip;
        var boss = top?.BossIcon;
        if (!ReferenceEquals(portrait, _portrait) || !ReferenceEquals(boss, _boss))
        {
            Unbind();
            if (portrait != null && GodotObject.IsInstanceValid(portrait))
            {
                _portrait = portrait;
                _portrait.Released += OpenHeroes;
                _arrow = Arrow(_portrait, "TrainingHeroDropdown");
            }
            if (boss != null && GodotObject.IsInstanceValid(boss))
            {
                _boss = boss;
                _boss.Released += OpenDominions;
                _bossArrow = Arrow(_boss, "TrainingDominionDropdown");
            }
        }
        _choosing = visible && Choosing;
        if (!visible || _choosing || Arena.Editing || !Arena.Ready) _pressed = null;
        if (_arrow != null && GodotObject.IsInstanceValid(_arrow) && GodotObject.IsInstanceValid(_portrait))
        {
            _arrow.Visible = visible && !_choosing;
            _arrow.Position = _portrait!.Size - new Vector2(9, 13);
        }
        if (_bossArrow != null && GodotObject.IsInstanceValid(_bossArrow) && boss != null && GodotObject.IsInstanceValid(boss))
        {
            if (visible && Arena.Player?.RunState is { } run)
            {
                // The native top bar normally hides this shortcut in boss rooms.
                if (!boss.Visible && run.BaseRoom?.RoomType == RoomType.Boss)
                {
                    boss.Visible = true;
                    boss.FocusMode = Control.FocusModeEnum.All;
                    top!.UpdateNavigation();
                }
                if (!ReferenceEquals(run.Dominion, _displayed))
                {
                    _displayed = run.Dominion;
                    try { boss.RefreshBossIcon(); }
                    catch (Exception ex) { Plugin.Log.Warn("无法刷新首领头像 " + ex.Message); }
                }
            }
            _bossArrow.Visible = visible && !_choosing;
            _bossArrow.Position = boss.Size - new Vector2(6, 10);
        }
        return _choosing;
    }

    private static Polygon2D Arrow(Control target, string name)
    {
        var arrow = new Polygon2D
        {
            Name = name, Color = ArenaUi.Gold,
            Polygon = [new Vector2(-7, -3), new Vector2(7, -3), new Vector2(0, 5)]
        };
        target.AddChild(arrow);
        return arrow;
    }

    private static void OpenDominions(NClickableControl anchor)
    {
        if (!ReferenceEquals(anchor, _boss) || _choosing || Choosing || !anchor.IsVisibleInTree()) return;
        try { DifficultyUi.OpenDominions(anchor); }
        catch (Exception ex)
        {
            ArenaUi.ClosePanel();
            Plugin.Log.Error("无法打开支配列表 " + ex);
            Arena.Notify(Lang.Text("支配列表加载失败，请查看游戏日志"));
        }
    }

    private static void OpenHeroes(NClickableControl anchor)
    {
        if (!ReferenceEquals(anchor, _portrait) || !Arena.Active || Arena.Busy || Arena.Editing ||
            ArenaUi.Blocked || _choosing || Choosing || !anchor.IsVisibleInTree()) return;
        try { SelectionUi.OpenHeroes(anchor); }
        catch (Exception ex)
        {
            ArenaUi.ClosePanel();
            Plugin.Log.Error("无法打开角色列表 " + ex);
            Arena.Notify(Lang.Text("角色列表加载失败，请查看游戏日志"));
        }
    }

    // Match both edges of a right-click against the same native hitbox. A press
    // consumed by cancelling a card or potion must never become a skin shortcut.
    internal static bool RightClick(NGame game, InputEventMouseButton click)
    {
        var down = _pressed;
        _pressed = null;
        if (!click.Pressed && down == null) return false;
        if (!Arena.Ready || Arena.Editing || ArenaUi.Blocked || _choosing || Choosing ||
            (click.ButtonMask & MouseButtonMask.Left) != 0 ||
            NCombatRoom.Instance is not { } room || Arena.Player is not { } player ||
            NRun.Instance?.GlobalUi?.TargetManager?.LastTargetingFinishedFrame == game.GetTree().GetFrame())
            return false;
        var over = game.GetViewport().GuiGetHoveredControl();
        if (over == null || !over.IsVisibleInTree()) return false;
        NCreature? target = null;
        if (_portrait != null && GodotObject.IsInstanceValid(_portrait) &&
            (over == _portrait || _portrait.IsAncestorOf(over)))
            target = room.GetCreatureNode(player.Creature);
        else
        {
            foreach (var body in room.CreatureNodes)
            {
                if (body.Hitbox is not { } hit || (hit != over && !hit.IsAncestorOf(over))) continue;
                target = body;
                break;
            }
        }
        if (target == null || !target.IsInteractable || !target.IsVisibleInTree() || target.Entity.IsDead ||
            (target.Entity != player.Creature && !target.Entity.IsEnemy)) return false;
        if (click.Pressed)
        {
            _pressed = target;
            _start = click.Position;
        }
        else if (ReferenceEquals(target, down) && _start.DistanceSquaredTo(click.Position) <= 144f)
            SkinBridge.Open(target);
        return true;
    }

    private static void Unbind()
    {
        if (_portrait != null && GodotObject.IsInstanceValid(_portrait)) _portrait.Released -= OpenHeroes;
        if (_arrow != null && GodotObject.IsInstanceValid(_arrow)) _arrow.QueueFree();
        if (_boss != null && GodotObject.IsInstanceValid(_boss)) _boss.Released -= OpenDominions;
        if (_bossArrow != null && GodotObject.IsInstanceValid(_bossArrow)) _bossArrow.QueueFree();
        _portrait = null;
        _arrow = null;
        _boss = null;
        _bossArrow = null;
        _displayed = null;
        _pressed = null;
        _choosing = false;
    }

    internal static void Detach()
    {
        Unbind();
        SkinBridge.Detach();
    }
}
