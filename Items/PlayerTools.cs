using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.ValueProps;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static class PlayerTools
{
    internal enum Tool { Draw, Energy, Stars, Heal, Hurt, Gold, Floor }
    internal const int MaxValue = 999_999_999; // Native energy ceiling.
    private static CombatId? _pending;
    internal static bool Busy => Arena.Active && _pending != null && _pending == CombatManager.Instance.CurrentCombatId;
    internal static bool ReadAmount(string text, int min, out int amount) =>
        int.TryParse(text.Trim(), min < 0 ? NumberStyles.AllowLeadingSign : NumberStyles.None, CultureInfo.InvariantCulture, out amount)
        && amount >= min && amount <= MaxValue;

    // Shortcuts change the current value, while the numeric panel sends an absolute target.
    // Both enter the same combat-scoped command and share its busy flag.
    internal static int ShortcutAmount(Tool tool, int current, bool decrease, bool shift)
    {
        if (tool == Tool.Draw) return 1;
        int step = shift ? 5 : 1;
        return tool is Tool.Energy or Tool.Stars
            ? (int)Math.Clamp((long)current + (decrease ? -step : step), 0, MaxValue)
            : step;
    }

    internal static void Quick(Tool tool, bool decrease = false)
    {
        if (!Arena.Ready || Arena.Editing || Modal || Arena.Player is not { } player ||
            player.Creature.CombatState is not { } battle || player.Creature.IsDead ||
            player.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } state ||
            CombatManager.Instance.CurrentCombatId is not { } combatId ||
            !new TrainingItems(player, battle).CanEdit) return;
        int current = tool == Tool.Stars ? state.Stars : state.Energy;
        int amount = ShortcutAmount(tool, current, decrease, Input.IsKeyPressed(Key.Shift));
        if (tool is Tool.Energy or Tool.Stars && amount == current) return;
        _ = Apply(player, combatId, tool, amount, quick: true);
    }

    internal static void Open()
    {
        if (!Arena.Ready || Busy || ItemsUi.Busy || Arena.Player is not { } player ||
            player.Creature.CombatState is not { } battle || player.PlayerCombatState is not { } state ||
            CombatManager.Instance.CurrentCombatId is not { } combatId) return;
        var hero = player.Creature;
        var session = new TrainingItems(player, battle);
        var resources = SpecialResources.For(player);
        var choices = resources.Choices.Where(resource => resource.Usable).ToArray();
        var shade = new ColorRect
        {
            Name = "TrainingPlayerTools", Color = new Color("020811a8"),
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        };
        var panel = Place(shade, new Panel
        {
            MouseFilter = Control.MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
        }, 0, 0, 742, 750);
        panel.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
        Text(panel, Lang.Text("角色调整"), 32, 20, 210, 54, 32, Gold);
        ActionButton(panel, Lang.Text("返回战斗"), 564, 24, 146, 48, ClosePanel);
        var hint = Text(panel, Lang.Text("调整数值后，点击右侧按钮或在输入框中按回车"), 32, 688, 680, 42, 19, Muted);
        Row(0, Tool.Draw, Lang.Text("抽牌"), Lang.Fmt($"手牌 {state.Hand.Cards.Count} / {CardPile.MaxCardsInHand}    抽牌堆 {state.DrawPile.Cards.Count}"), 1, Lang.Text("抽牌"));
        Row(1, Tool.Energy, Lang.Text("当前能量"), Lang.Fmt($"现有 {state.Energy} 点，可设为 0"), state.Energy, Lang.Text("设定能量"));
        Row(2, Tool.Stars, Lang.Text("特殊资源"), Lang.Fmt($"现有 {state.Stars} 点，可设为 0"), state.Stars, Lang.Text("设定资源"));
        Row(3, Tool.Heal, Lang.Text("恢复生命"), Lang.Fmt($"生命 {hero.CurrentHp} / {hero.MaxHp}"), 10, Lang.Text("恢复生命"));
        Row(4, Tool.Hurt, Lang.Text("失去生命"), BattleRules.LockPlayer ? Lang.Text("无视格挡，最低保留 1 点生命") : Lang.Text("无视格挡，可能致死"), 1, Lang.Text("失去生命"));
        Row(5, Tool.Gold, Lang.Text("金币"), Lang.Fmt($"现有 {player.Gold} 枚，可设为 0"), player.Gold, Lang.Text("设定金币"));
        Row(6, Tool.Floor, Lang.Text("当前楼层"), Lang.Text("只改总楼层，地图和难度不变"), player.RunState.TotalFloor, Lang.Text("设定楼层"));
        shade.Resized += () => Center(panel, shade.Size);
        shade.GuiInput += input =>
        {
            if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
                ClosePanel();
        };
        OpenPanel(shade);
        Center(panel, shade.Size);

        void Row(int index, Tool tool, string name, string detail, int initial, string apply)
        {
            int y = 92 + index * 84;
            int min = tool is Tool.Draw or Tool.Heal or Tool.Hurt ? 1 : 0;
            int selected = resources.NativeFirst ? choices.Length : 0;
            ExtraResource? special = null;
            int Limit() => special?.Maximum ?? MaxValue;
            Place(panel, new ColorRect { Color = new Color("304557"), MouseFilter = Control.MouseFilterEnum.Ignore },
                32, y - 5, 678, 1);
            Text(panel, name, 32, y + 5, 258, 38, 23, Cream);
            var description = Text(panel, detail, 32, y + 43, 250, 36, 17, tool == Tool.Hurt && !BattleRules.LockPlayer
                ? new Color("ffad91") : Muted);
            var field = Place(panel, new LineEdit
            {
                Text = Math.Clamp(initial, min, MaxValue).ToString(CultureInfo.InvariantCulture),
                Alignment = HorizontalAlignment.Center, SelectAllOnFocus = true
            }, 342, y + 16, 144, 52);
            field.AddThemeFontSizeOverride("font_size", 22);
            field.AddThemeColorOverride("font_color", Aqua);
            field.AddThemeStyleboxOverride("normal", Box("081420", "365365"));
            field.AddThemeStyleboxOverride("focus", Box("081420", "d3b574", 10, 2));
            ActionButton(panel, "−", 290, y + 16, 46, 52, () => Adjust(-1));
            ActionButton(panel, "+", 492, y + 16, 46, 52, () => Adjust(1));
            ActionButton(panel, apply, 564, y + 16, 146, 52, Submit, true);
            field.TextSubmitted += _ => Submit();
            if (tool == Tool.Stars && choices.Length != 0)
            {
                // Give the character's own currency the first slot. The native
                // balance remains available when experimenting with off-class cards.
                SelectResource();
                var cycle = ActionButton(panel, Lang.Text("切换"), 188, y + 4, 86, 39, () =>
                {
                    selected = (selected + 1) % (choices.Length + 1);
                    SelectResource();
                });
                cycle.TooltipText = Lang.Text("切换要调整的特殊资源");
            }

            void SelectResource()
            {
                special = selected < choices.Length ? choices[selected] : null;
                min = special?.Minimum ?? 0;
                int amount = special?.Amount ?? state.Stars;
                description.Text = Lang.Fmt($"{special?.Name ?? Lang.Text("原生")}  ·  现有 {amount} 点");
                field.Text = amount.ToString(CultureInfo.InvariantCulture);
            }

            void Adjust(int delta)
            {
                int next = ReadAmount(field.Text, min, out int n) ? (int)Math.Clamp((long)n + delta, min, Limit()) : min;
                field.Text = next.ToString(CultureInfo.InvariantCulture);
            }

            void Submit()
            {
                if (!shade.IsVisibleInTree() || shade.IsQueuedForDeletion() || Arena.Editing) return;
                int max = Limit();
                if (!ReadAmount(field.Text, min, out int amount) || amount > max)
                {
                    hint.Text = Lang.Fmt($"请输入 {min} 至 {max} 之间的整数");
                    field.GrabFocus();
                    field.SelectAll();
                    return;
                }
                if (!session.CanEdit || CombatManager.Instance.CurrentCombatId != combatId || hero.IsDead ||
                    special?.Usable == false)
                {
                    hint.Text = Lang.Text("请等到自己的出牌阶段再调整");
                    return;
                }
                // Release modal input before the game plays animations or requests a card choice.
                ClosePanel();
                if (special != null) _ = SetSpecial(special, combatId, amount);
                else _ = Apply(player, combatId, tool, amount);
            }
        }
    }

    private static async Task SetSpecial(ExtraResource resource, CombatId id, int amount)
    {
        await resource.SetAmount(amount);
        if (!Arena.Ready || CombatManager.Instance.CurrentCombatId != id) return;
        int actual = resource.Amount;
        Arena.Notify(!resource.Usable ? Lang.Text("特殊资源暂时不可用") : actual == amount
            ? Lang.Fmt($"{resource.Name}已设为 {actual}") : Lang.Fmt($"受战斗效果影响，{resource.Name}当前为 {actual}"));
    }

    internal static async Task Apply(Player player, CombatId id, Tool tool, int amount, bool quick = false)
    {
        bool Current() => Arena.Ready && ReferenceEquals(Arena.Player, player) &&
            CombatManager.Instance.CurrentCombatId == id;
        if (!Current() || Busy || player.PlayerCombatState is not { } state) return;
        _pending = id;
        try
        {
            var hero = player.Creature;
            string result;
            switch (tool)
            {
                case Tool.Draw:
                    // As in the game's draw console command, bind the task before waiting for
                    // any choice. Keep the training controls busy through the resumed action.
                    var context = new HookPlayerChoiceContext(player, player.NetId, GameActionType.Combat);
                    var draw = CardPileCmd.Draw(context, amount, player);
                    await context.AssignTaskAndWaitForPauseOrCompletion(draw);
                    int drawn = (await draw).Count();
                    result = Lang.Fmt($"抽到 {drawn} 张牌，当前手牌 {state.Hand.Cards.Count} 张");
                    break;
                case Tool.Energy:
                    // Explicit edits still set the X value while infinite is on.
                    if (ResourceRules.Infinite(state, tool)) state.Energy = amount;
                    else await PlayerCmd.SetEnergy(amount, player);
                    result = state.Energy == amount ? Lang.Fmt($"当前能量已设为 {amount}") :
                        Lang.Fmt($"受战斗效果影响，当前能量为 {state.Energy}");
                    break;
                case Tool.Stars:
                    if (ResourceRules.Infinite(state, tool)) state.Stars = amount;
                    else await PlayerCmd.SetStars(amount, player);
                    result = state.Stars == amount ? Lang.Fmt($"特殊资源已设为 {amount}") :
                        Lang.Fmt($"受战斗效果影响，当前特殊资源为 {state.Stars}");
                    break;
                case Tool.Gold:
                    if (amount is < 0 or > MaxValue) return;
                    // This edits the training balance directly, without simulating a reward or purchase.
                    player.Gold = amount;
                    ResourceRules.NotifyChanged();
                    result = Lang.Fmt($"当前金币已设为 {player.Gold}");
                    break;
                case Tool.Floor:
                    result = TrainingFloor.ApplyFloor(amount) ? Lang.Fmt($"当前楼层已设为 {player.RunState.TotalFloor}") :
                        Lang.Text("当前无法调整楼层");
                    break;
                case Tool.Heal:
                    int missing = hero.MaxHp - hero.CurrentHp;
                    if (missing > 0) await CreatureCmd.Heal(hero, Math.Min(amount, missing));
                    result = missing > 0 ? Lang.Fmt($"恢复后生命 {hero.CurrentHp} / {hero.MaxHp}") : Lang.Text("生命已满");
                    break;
                case Tool.Hurt:
                    // Use the same damage flags as Offering. The arena's HP floor is applied
                    // after damage modifiers, so the normal HP loss and damage hooks still run.
                    await CreatureCmd.Damage(new BlockingPlayerChoiceContext(), hero, amount,
                        ValueProp.Unblockable | ValueProp.Unpowered | ValueProp.Move, hero);
                    result = Lang.Fmt($"自伤后生命 {hero.CurrentHp} / {hero.MaxHp}");
                    break;
                default:
                    return;
            }
            if (Current()) await CombatManager.Instance.CheckWinCondition();
            // Native counters give immediate feedback. Keep the view clear on repeated clicks.
            if (Current() && (!quick || (tool == Tool.Energy && state.Energy != amount) ||
                (tool == Tool.Stars && state.Stars != amount)))
                Arena.Notify(result);
        }
        catch (Exception e)
        {
            Plugin.Log.Error($"训练场角色调整失败 {tool} {e}");
            if (Current()) Arena.Notify(Lang.Text("操作中断，请检查当前战斗状态"));
        }
        finally
        {
            if (_pending == id) _pending = null;
        }
    }
}
