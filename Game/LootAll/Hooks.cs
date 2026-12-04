using System.Reflection;
using Keen.Game2.Client.GameSystems.Interaction;
using Keen.Game2.Client.UI.TerminalScreen.Inventory;
using Keen.VRage.Library.Localization;
using SE2Core;

namespace SE2LootAll.Game;

/// <summary>
/// Features (one per thing the player notices) and every game hook each needs.
/// - Messages:   short on-screen notices ("Looted 5 stacks", "Inventory full").
/// - LootButton: "Loot all" (tall, arrow left) and "Deposit all" (arrow right) buttons in the
///               50 px gap the game leaves between the two panels of the inventory screen.
/// - ShiftLoot:  Shift+F on a highlighted container/backpack loots it without opening the screen.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Messages = null!, LootButton = null!, ShiftLoot = null!;

    public static PropertyInfo? GridInventoryInteraction;

    public static void Declare()
    {
        Messages = Feature.Define("On-screen notices", f =>
        {
            f.Prefix(typeof(TextManager), "GetText", typeof(Hooks), nameof(GetTextPrefix),
                pick: m => m.IsPublic && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(LocKey),
                allOverloads: true);
        });

        LootButton = Feature.Define("Loot all / deposit all buttons in the inventory screen", f =>
        {
            // OnLoaded, not InitializeComponent: that one is tiny and gets inlined into the
            // constructor, so a patch on it never runs. OnLoaded is virtual (never inlined) and
            // fires each time the screen shows; Inject adds the buttons once per view.
            f.Postfix(typeof(GridInventory), "OnLoaded", typeof(Hooks), nameof(GridInventoryLoadedPostfix));
            GridInventoryInteraction = f.NeedProperty(typeof(GridInventoryViewModel), "Interaction");
        });

        ShiftLoot = Feature.Define("Shift+F loots the highlighted container", f =>
        {
            f.Prefix(typeof(UseTerminalAction), "InteractPrimaryStart", typeof(Hooks), nameof(UseTerminalPrimaryPrefix));
        });
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Messages.Run(Notify.Flush);
    }

    // ---- Messages ----
    private static bool GetTextPrefix(LocKey textId, ref string __result)
    {
        if (!Notify.TryGetText(textId, out var text))
            return true;
        __result = text;
        return false;
    }

    // ---- Loot button ----
    private static void GridInventoryLoadedPostfix(GridInventory __instance) => LootButtonUI.Inject(__instance);

    // ---- Shift+F ----
    /// <summary>
    /// The game's "use" on a terminal/container target (F). With the loot modifier held we loot instead
    /// and skip opening the screen - only in that case; every other use runs untouched.
    /// </summary>
    private static bool UseTerminalPrimaryPrefix(UseTerminalAction __instance)
    {
        // Shift is also sprint: only take over F for targets that actually hold an inventory, so
        // sprinting into a control panel, LCD etc. still opens it normally.
        if (!KeyPoller.LootModifierHeld() || !ShiftLootClient.HasInventory(__instance.Entity, __instance is UseOpenContainer))
            return true;
        ShiftLootClient.Start(__instance.Entity, __instance.Interactor);
        return false;
    }

}
