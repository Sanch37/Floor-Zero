namespace TrainingGround;

// Adding an item uses the compendium. Edits belong to the deck screen and
// relic bar, sharing the same combat lock so a room transition cannot race them.
internal static class ItemsUi
{
    internal static bool Busy => ItemCompendium.Busy || DeckEditing.Busy || RelicMenu.Busy;

    internal static void Open(string category)
    {
        if (!Arena.Active || !Arena.Ready || Arena.Player is not { } player ||
            player.Creature.CombatState is not { } battle || Arena.Editing || ArenaUi.Blocked ||
            category is not ("card" or "relic" or "potion")) return;
        ItemCompendium.Open(category, player, new TrainingItems(player, battle));
    }

    internal static void Close()
    {
        RelicMenu.Close();
        HandSwap.Reset();
        DeckEditing.Close();
        ItemCompendium.Close();
    }
}
