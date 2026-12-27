using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace TrainingGround;

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
[HarmonyPatchCategory("Menu")]
internal static class MainMenuEntry
{
    private const string ButtonName = "TrainingGroundButton";

    // Insert before the menu connects its focus arrows to all native text buttons.
    [HarmonyPrefix]
    private static void InsertButton(NMainMenu __instance)
    {
        if (Arena.Active) Arena.Release();
        // A changed menu layout in a newer build must not prevent the native
        // menu from loading.
        try { AddEntry(__instance); SettingsIntegration.Register(); }
        catch (Exception e) { Plugin.Log.Error("无法添加训练场按钮 " + e); }
    }

    private static void AddEntry(NMainMenu __instance)
    {
        var list = __instance.GetNodeOrNull<Control>("MainMenuTextButtons");
        if (list == null || list.HasNode(ButtonName))
            return;

        var multiplayer = list.GetNodeOrNull<NMainMenuTextButton>("MultiplayerButton");
        if (multiplayer == null)
            return;

        // Keep the native theme, controller handling and hover animations. Omit
        // signal connections so the new entry never opens Multiplayer.
        var button = (NMainMenuTextButton)multiplayer.Duplicate((int)Node.DuplicateFlags.Scripts);
        button.Name = ButtonName;
        button.Visible = true;
        button.FocusMode = Control.FocusModeEnum.All;
        var label = button.GetChild<Label>(0);
        // MegaLabel requires an explicit font even when English needs no substitute.
        var originalFont = multiplayer.GetChild<Label>(0).GetThemeFont("font");
        void Translate()
        {
            label.Text = Lang.Text("第零层");
            label.AddThemeFontOverride("font",
                FontManager.GetSubstituteFont(Lang.Code, FontType.Regular) ?? originalFont);
        }
        Translate();
        var loc = LocManager.Instance;
        if (loc != null)
        {
            loc.SubscribeToLocaleChange(Translate);
            button.TreeExiting += () => loc.UnsubscribeToLocaleChange(Translate);
        }
        label.Resized += () => label.PivotOffset = label.Size * 0.5f;
        StartMenu.Bind(__instance, button);

        // The existing VBox handles Continue/Abandon and hidden Timeline rows.
        list.AddChild(button);
        list.MoveChild(button, 0);
        label.PivotOffset = label.Size * 0.5f;
    }
}
