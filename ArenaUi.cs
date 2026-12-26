using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using static Godot.Control;

namespace TrainingGround;

internal static class ArenaUi
{
    private const int Width = 344, Height = 870;
    private static CanvasLayer? _layer;
    private static Control? _panel, _curtain, _result;
    private static Panel _drawer = null!;
    private static Button _tab = null!, _enemy = null!, _lockHero = null!, _lockEnemy = null!;
    private static Button _reset = null!, _retry = null!;
    private static Label _notice = null!;
    private static readonly List<Button> Items = new();
    private static ulong _hideNotice, _holdOpen, _lastUiTick;
    private static bool _expanded;
    private static float _slide;
    private static Vector2 _layoutSize;
    private static SceneTree? _tree;
    internal static readonly Color Gold = new("efc851"), Cream = new("fff6e2"), Muted = new("d1d7d4"), Aqua = new("89e6cd");
    internal static Control Root { get; private set; } = null!;
    internal static Control Hud { get; private set; } = null!;
    internal static Theme Theme => Root.Theme;
    internal static bool Modal => _panel != null || _curtain != null;
    internal static bool IsPanel(Control? panel) => panel != null && ReferenceEquals(_panel, panel);
    internal static bool Blocked => Modal || GameBlocked;
    internal static bool GameBlocked => NRun.Instance == null ||
        NCapstoneContainer.Instance?.InUse == true || NOverlayStack.Instance?.ScreenCount > 0 ||
        NModalContainer.Instance?.OpenModal != null;

    internal static void Attach()
    {
        if (GodotObject.IsInstanceValid(_layer)) Detach();
        _tree = (SceneTree)Engine.GetMainLoop();
        var game = NGame.Instance!;
        _layer = new CanvasLayer { Name = "TrainingGround", Layer = 80, ProcessMode = Node.ProcessModeEnum.Always };
        game.AddChild(_layer);
        Root = new Control { Theme = ArenaStyle.CreateTheme(), Name = "TrainingUi", MouseFilter = MouseFilterEnum.Ignore };
        _layer.AddChild(Root);
        Root.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        // Keep the persistent tools on the game's own canvas, after the run but
        // before inspection, hover tips and dialogs. Root still owns modal UI.
        Hud = new Control
        {
            Name = "TrainingHud", Theme = Theme, MouseFilter = MouseFilterEnum.Ignore,
            ProcessMode = Node.ProcessModeEnum.Always, ZAsRelative = false
        };
        game.RootSceneContainer.AddSibling(Hud);
        Hud.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _holdOpen = _hideNotice = 0;
        _lastUiTick = Time.GetTicksMsec();
        _expanded = false;
        _slide = 0;
        _layoutSize = Vector2.Zero;
        TrainingPreferences.Load();
        BuildDrawer();
        Presentation.Attach();
        _notice = Text(Root, "", 0, 0, 810, 52, 22, Gold);
        _notice.HorizontalAlignment = HorizontalAlignment.Center;
        _notice.AddThemeStyleboxOverride("normal", Box("09141ff0", "645238", 13));
        _notice.Visible = false;
        _tree.ProcessFrame += Tick;
    }

    internal static void Detach()
    {
        if (_tree != null) _tree.ProcessFrame -= Tick;
        _tree = null;
        TrainingTips.Clear();
        StageView.Detach();
        TrainingItems.ClearDeckUndo();
        Presentation.Detach();
        Behaviors.Reset();
        DrawPicker.Reset();
        ClosePanel();
        Remove(ref _curtain);
        ItemsUi.Close();
        BestiaryPicker.Detach();
        ArenaInput.Detach();
        CombatShortcuts.Detach();
        Items.Clear();
        if (GodotObject.IsInstanceValid(Hud))
        {
            Hud.Hide();
            Hud.QueueFree();
        }
        Hud = null!;
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer!.Visible = false;
            _layer.QueueFree();
        }
        _result = null;
        _layer = null;
        Root = null!;
        ArenaStyle.Release();
    }

    private static void BuildDrawer()
    {
        _drawer = Place(Hud, new Panel { Name = "TrainingDrawer", MouseFilter = MouseFilterEnum.Stop }, 0, 0, Width, Height);
        _drawer.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        _tab = ActionButton(Hud, Lang.Text("工具栏"), 0, 0, 132, 52, () => _holdOpen = Time.GetTicksMsec() + 1700);
        _tab.Name = "TrainingToolbar";
        _tab.AddThemeFontSizeOverride("font_size", 25);
        Text(_drawer, Lang.Text("工具栏"), 28, 20, 119, 56, 32, Gold);
        Button memory = null!;
        memory = ActionButton(_drawer, "", 155, 24, 161, 47, () =>
        {
            TrainingPreferences.Toggle();
            ShowMemory();
        });
        memory.Name = "RememberTraining";
        memory.AddThemeFontSizeOverride("font_size", 20);
        void ShowMemory()
        {
            memory.Text = TrainingPreferences.Enabled ? Lang.Text("记住设置  开") : Lang.Text("记住设置  关");
            memory.AddThemeColorOverride("font_color", TrainingPreferences.Enabled ? Gold : Cream);
            memory.TooltipText = Lang.Text("记住锁血、陀螺、倍速、预览音效和显示开关。无限资源按角色记忆。关闭后下次使用默认值。");
        }
        ShowMemory();
        _enemy = BestiaryTile.Create(Hud, BestiaryPicker.Open);
        Divider(83);
        _lockHero = ActionButton(_drawer, "", 28, 96, 288, 52, () =>
        {
            BattleRules.LockPlayer = !BattleRules.LockPlayer;
            TrainingPreferences.Changed();
            RefreshLocks();
        });
        _lockEnemy = ActionButton(_drawer, "", 28, 149, 288, 52, () =>
        {
            BattleRules.LockEnemies = !BattleRules.LockEnemies;
            TrainingPreferences.Changed();
            RefreshLocks();
        });
        RefreshLocks();
        Divider(212);
        Items.Clear();
        AddItem("card", Lang.Text("添加卡牌"), 225).TooltipText = Lang.Text("打开卡牌总览，选中的牌加入牌组和手牌");
        AddItem("relic", Lang.Text("添加遗物"), 286).TooltipText = Lang.Text("打开遗物收集");
        AddItem("potion", Lang.Text("添加药水"), 347).TooltipText = Lang.Text("打开药水研究所");
        Divider(412);
        Tool(Lang.Text("角色调整"), 28, 426, PlayerTools.Open).TooltipText = Lang.Text("调整抽牌、能量、特殊资源、生命、金币和楼层");
        Tool(Lang.Text("怪物调整"), 176, 426, Behaviors.OpenTraining).TooltipText = Lang.Text("选择场上怪物，编辑行动循环、当前生命、最大生命或切换支持的阶段");
        Tool(Lang.Text("动作预览"), 28, 485, Behaviors.OpenPreview).TooltipText = Lang.Text("预览角色和怪物的动作，可单独开关特效和音效");
        Tool(Lang.Text("镜头特效"), 176, 485, StageView.Open).TooltipText = Lang.Text("用滚轮缩放、拖动画面，分别控制伤害数字、意图、血条、状态图标和战斗粒子");
        Tool(Lang.Text("训练预设"), 28, 544, Presets.Open).TooltipText = Lang.Text("保存、载入训练配置和牌序，或通过分享码导入和导出构筑");
        Tool(Lang.Text("构筑对比"), 176, 544, Presets.Compare).TooltipText = Lang.Text("保存或切换 A、B 两套构筑，保留当前对手、难度和楼层");
        Divider(610);
        _reset = ActionButton(_drawer, Lang.Text("重置角色"), 28, 624, 140, 53, ResetHero);
        _reset.TooltipText = Lang.Text("恢复角色初始牌组、遗物和药水，保留对手与难度");
        _retry = ActionButton(_drawer, Lang.Text("重新挑战"), 176, 624, 140, 53, () => _ = Arena.Restart());
        _retry.TooltipText = Lang.Text("恢复生命，保留当前配置并重新洗牌发牌");
        ActionButton(_drawer, Lang.Text("退出训练场"), 28, 687, 140, 53, () => _ = Arena.Exit())
            .TooltipText = Lang.Text("结束本次训练并返回主菜单。已保存的训练预设会保留。");
        Tool(Lang.Text("回到开局"), 176, 687, () => _ = Arena.ReloadOpening()).TooltipText = Lang.Text("读回这一场开战时的构筑和牌序，撤回开战后的改动");
        Text(_drawer, Lang.Text("点牌组编辑卡牌　右键调整遗物"), 12, 753, Width - 24, 26, 17, Cream).HorizontalAlignment = HorizontalAlignment.Center;
        Text(_drawer, Lang.Text("右键手牌换牌　右键抽牌堆选牌"), 12, 778, Width - 24, 26, 17, Cream).HorizontalAlignment = HorizontalAlignment.Center;
        Text(_drawer, Lang.Text("右键角色或怪物更换外观"), 12, 803, Width - 24, 26, 17, Cream).HorizontalAlignment = HorizontalAlignment.Center;
        Text(_drawer, Lang.Text("训练不计入战绩"), 12, 829, Width - 24, 23, 15, Muted).HorizontalAlignment = HorizontalAlignment.Center;
        _drawer.Visible = _tab.Visible = _enemy.Visible = false;

        Button AddItem(string key, string caption, int y) =>
            Tool(caption, 28, y, () => ItemsUi.Open(key), 288);

        Button Tool(string caption, int x, int y, Action action, int width = 140)
        {
            var button = ActionButton(_drawer, caption, x, y, width, 54, action);
            Items.Add(button);
            return button;
        }

        void Divider(float y)
        {
            var line = new Gradient
            {
                Offsets = [0, .15f, .85f, 1],
                Colors = [new Color("efd29000"), new Color("efd290aa"), new Color("efd290aa"), new Color("efd29000")]
            };
            Place(_drawer, new TextureRect
            {
                Texture = new GradientTexture1D { Gradient = line }, MouseFilter = MouseFilterEnum.Ignore,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize
            }, 25, y, Width - 50, 2);
        }
    }

    private static void ResetHero()
    {
        if (!Arena.Editing && Arena.Player is { } player) _ = Arena.ChooseHero(player.Character);
    }

    private static void RefreshLocks()
    {
        Render(_lockHero, Lang.Text("角色锁血"), BattleRules.LockPlayer);
        Render(_lockEnemy, Lang.Text("怪物锁血"), BattleRules.LockEnemies);
        static void Render(Button b, string caption, bool on)
        {
            ArenaStyle.TickBox(b, caption, on);
            b.TooltipText = on ? Lang.Text("正常受伤，最低保留 1 点生命。点击关闭") : Lang.Text("点击开启，致命伤害后保留 1 点生命");
        }
    }

    internal static void Tick()
    {
        if (!Arena.Active || !GodotObject.IsInstanceValid(Root) || !GodotObject.IsInstanceValid(Hud)) return;
        TrainingPreferences.Tick();
        Behaviors.TickPreview();
        Presentation.Tick(!Blocked && !Arena.Busy);
        StageView.Tick();
        TrainingTips.Tick();
        if (!Presentation.Capturing) TopMode.Tick();
        var now = Time.GetTicksMsec();
        // Match the drawer's hover timer even during slow motion and hit stop.
        float elapsed = Math.Min(now - _lastUiTick, 100UL) * .001f;
        _lastUiTick = now;
        var size = Root.Size;
        if (_notice.Visible)
        {
            _notice.Visible = !Presentation.Hidden && now < _hideNotice && NCapstoneContainer.Instance?.InUse != true;
            Center(_notice, size, 0.17f);
        }
        if (_result != null) Center(_result, size, 0.74f);
        var blocked = Blocked || Arena.Busy || Presentation.Capturing;
        bool choosing = ArenaInput.Tick(!blocked);
        if (choosing && !Arena.Ended) blocked = true;
        Behaviors.Tick(!blocked && Arena.Ready && StageView.IntentsVisible);
        if (_result != null) _result.Visible = !blocked;
        if (blocked)
        {
            _drawer.Visible = _tab.Visible = _enemy.Visible = _expanded = false;
            _slide = 0;
            CombatShortcuts.Tick(false);
            return;
        }
        size = Hud.Size;
        var scale = Math.Clamp((size.Y - 28f) / Height, 0.2f, 1f);
        float y = (size.Y - Height * scale) / 2f;
        bool resized = size != _layoutSize;
        if (resized)
        {
            _layoutSize = size;
            _drawer.Scale = _tab.Scale = _enemy.Scale = new Vector2(scale, scale);
            _tab.Position = new Vector2(0, size.Y * .46f - _tab.Size.Y * scale * .5f);
            _enemy.Position = new Vector2(size.X - (_enemy.Size.X + 12) * scale, size.Y * .46f - _enemy.Size.Y * scale * .5f);
        }
        if (_tab.Visible && _tab.IsHovered() && !PointerOverTip()) _holdOpen = now + 400;
        if (_expanded && new Rect2(0, y, Width * scale + 12, Height * scale).HasPoint(Hud.GetLocalMousePosition()))
            _holdOpen = now + 170;
        _expanded = now < _holdOpen;
        float target = _expanded ? 1f : 0f;
        if (_slide != target || resized)
        {
            _slide = Mathf.MoveToward(_slide, target, elapsed * 7.8f);
            _drawer.Position = new Vector2((-Width - 4) * (1 - _slide) * (1 - _slide) * scale, y);
        }
        _drawer.Visible = _slide > 0;
        _tab.Visible = _slide == 0;
        _enemy.Visible = _result == null;
        _enemy.Disabled = !Arena.Ready;
        CombatShortcuts.Tick(Arena.Ready);
        if (_expanded)
            foreach (var b in Items) b.Disabled = !Arena.Ready;
    }

    internal static void Toast(string message)
    {
        if (_tree == null || !GodotObject.IsInstanceValid(_notice)) return;
        _notice.Text = message;
        _hideNotice = Time.GetTicksMsec() + 3100;
        _notice.Visible = true;
        _notice.MoveToFront();
    }

    internal static void Loading(string status)
    {
        StageView.ReleaseRoom();
        TrainingItems.ClearDeckUndo();
        Presentation.Reset();
        Behaviors.Reset();
        DrawPicker.Reset();
        ClosePanel();
        ItemsUi.Close();
        Remove(ref _result);
        Remove(ref _curtain);
        _holdOpen = 0;
        _notice.Visible = false;
        var veil = new ColorRect { Color = new Color("09121df4"), MouseFilter = MouseFilterEnum.Stop };
        _curtain = veil;
        Root.AddChild(veil);
        veil.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var message = Text(veil, status + "…", 0, 0, 0, 0, 34, Gold);
        message.HorizontalAlignment = HorizontalAlignment.Center;
        message.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        NHotkeyManager.Instance?.AddBlockingScreen(veil);
    }

    internal static void FinishLoading()
    {
        Remove(ref _curtain);
        if (Arena.Opponent is { } enemy)
            _enemy.TooltipText = Arena.Lineup.Count > 1 ? Lang.Fmt($"当前编队　{SelectionUi.NameOf(enemy)} 等 {Arena.Lineup.Count} 个目标")
                : Lang.Fmt($"当前对手　{SelectionUi.NameOf(enemy)}");
        // Some single picks spawn several mandatory companions. Only the room
        // knows the total, so catch those crossings after the lineup is built.
        if (!_notice.Visible && Arena.Player?.Creature.CombatState is { Enemies.Count: > 10 } combat)
            Toast(Lang.Fmt($"含同伴共 {combat.Enemies.Count} 个敌人，可能影响帧率"));
    }

    internal static void OpenPanel(Control panel)
    {
        ClosePanel();
        _holdOpen = 0;
        _panel = panel;
        Root.AddChild(panel);
        panel.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        panel.Modulate = new Color(1f, 1f, 1f, 0f);
        panel.CreateTween().SetIgnoreTimeScale().TweenProperty(panel, "modulate:a", 1f, .11).SetEase(Tween.EaseType.Out);
        NHotkeyManager.Instance?.AddBlockingScreen(panel);
    }

    internal static void ClosePanel()
    {
        Behaviors.EndPreview();
        Remove(ref _panel);
    }

    private static void Remove(ref Control? node)
    {
        var old = node;
        node = null;
        if (old == null || !GodotObject.IsInstanceValid(old)) return;
        NHotkeyManager.Instance?.RemoveBlockingScreen(old);
        old.Visible = false;
        old.QueueFree();
    }

    internal static bool HandleEscape()
    {
        if (Behaviors.Busy) return true;
        if (_curtain != null) return true;
        if (_panel == null) return false;
        if (DeckEditing.ClosePicker()) return true;
        ItemsUi.Close();
        ClosePanel();
        return true;
    }

    internal static void ShowResult(bool won)
    {
        Presentation.Reset();
        Behaviors.Reset();
        DrawPicker.Reset();
        ItemsUi.Close();
        ClosePanel();
        Remove(ref _result);
        var result = new Panel { Size = new Vector2(838, 104) };
        _result = result;
        Root.AddChild(result);
        result.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(result, won ? Lang.Text("训练胜利") : Lang.Text("训练结束"), 26, 14, 182, 44, 27, Gold);
        Text(result, Lang.Text("本次不计入战绩"), 27, 56, 189, 28, 17, Muted);
        ActionButton(result, Lang.Text("再来一次"), 218, 24, 142, 56, () => _ = Arena.Restart(), true);
        ActionButton(result, Lang.Text("回到开局"), 370, 24, 142, 56, () => _ = Arena.ReloadOpening()).Disabled = !Arena.CanReloadOpening;
        ActionButton(result, Lang.Text("更换对手"), 522, 24, 142, 56, BestiaryPicker.Open);
        ActionButton(result, Lang.Text("退出"), 674, 24, 138, 56, () => _ = Arena.Exit());
        Center(result, Root.Size, 0.74f);
    }

    internal static void Center(Control control, Vector2 viewport, float vertical = 0.5f)
    {
        if (control.Size.X <= 0 || control.Size.Y <= 0) return;
        float scale = Math.Clamp(Math.Min((viewport.X - 30f) / control.Size.X,
            (viewport.Y - 30f) / control.Size.Y), 0.1f, 1f);
        control.Scale = Vector2.One * scale;
        control.Position = (viewport - control.Size * scale) * new Vector2(0.5f, vertical);
    }

    internal static T Place<T>(Control parent, T control, float x, float y, float w, float h) where T : Control
    {
        parent.AddChild(control);
        control.Position = new Vector2(x, y);
        control.Size = new Vector2(w, h);
        return control;
    }

    internal static Label Text(Control parent, string caption, int x, int y, int w, int h, int size, Color color)
    {
        var label = new Label
        {
            Text = caption, ClipText = true, MouseFilter = MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        ArenaStyle.Lettering(label, size, color == Gold);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", size);
        return Place(parent, label, x, y, w, h);
    }

    // Native tip controls ignore mouse events. Check the visible entries at the
    // pointer only, so a covered button cannot fire through text or card tips.
    internal static bool PointerOverTip()
    {
        if (NGame.Instance?.HoverTipsContainer is not { } tips) return false;
        for (int i = 0; i < tips.GetChildCount(); ++i)
        {
            if (tips.GetChild(i) is not NHoverTipSet set || !set.IsVisibleInTree()) continue;
            for (int j = 0; j < set.GetChildCount(); ++j)
            {
                var group = set.GetChild(j);
                for (int k = 0; k < group.GetChildCount(); ++k)
                    if (group.GetChild(k) is Control entry && entry.IsVisibleInTree() &&
                        new Rect2(Vector2.Zero, entry.Size).HasPoint(entry.GetLocalMousePosition()))
                        return true;
            }
        }
        return false;
    }

    internal static Button ActionButton(Control parent, string caption, int x, int y, int w, int h,
        Action clicked, bool accent = false)
    {
        var button = new Button
        {
            Text = caption, ClipText = true, FocusMode = FocusModeEnum.None, MouseDefaultCursorShape = CursorShape.PointingHand,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        ArenaStyle.StyleButton(button, accent, w, h);
        TrainingTips.Attach(button);
        button.Pressed += () =>
        {
            if (!Arena.Active || Arena.Busy || button.IsQueuedForDeletion() || !button.IsVisibleInTree()) return;
            if (parent == _drawer && Arena.Editing &&
                (button == _retry || button == _reset || button == _lockHero || button == _lockEnemy || Items.Contains(button)))
                return;
            try
            {
                if (!Root.IsAncestorOf(button) && PointerOverTip()) return;
                clicked();
            }
            catch (Exception e) { Plugin.Log.Error("训练菜单操作失败 " + e); NotifyFailure(); }
        };
        return Place(parent, button, x, y, w, h);
        static void NotifyFailure() { ArenaUi.ClosePanel(); Arena.Notify(Lang.Text("操作失败，请查看游戏日志")); }
    }

    internal static StyleBoxFlat Box(string fill, string border, int corner = 10, int thickness = 1)
    {
        var style = new StyleBoxFlat { BgColor = new Color(fill), BorderColor = new Color(border) };
        style.SetCornerRadiusAll(corner);
        style.SetBorderWidthAll(thickness);
        return style;
    }
}
