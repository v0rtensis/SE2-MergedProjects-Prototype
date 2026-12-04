using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Client.UI.TerminalScreen.Inventory;
using Keen.Game2.Simulation.StreamedUI.Terminal;
using Keen.Game2.Simulation.StreamedUI.Terminal.Inventories;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;
using KTaskExtensions = Keen.VRage.Library.Threading.TaskExtensions;

namespace SE2LootAll.Game;

/// <summary>
/// The "Loot all" and "Deposit all" buttons. The inventory screen (GridInventory) lays its two panels
/// out in a 3-column Grid: left panel (877 px) | 50 px gap | right panel (877 px). The buttons go
/// into that gap, stacked and vertically centred, so neither panel moves:
///   LOOT ALL    - double height, arrow left: storage (right) -> your inventory (left)
///   DEPOSIT ALL - double height, arrow right: your inventory (left) -> storage (right)
/// The gap's Grid is only visible while the screen has a valid connection (game binding), so the
/// buttons vanish with the panels. Look: the hide-empty button's own style classes (thin light
/// outline, hover/pressed) with a drawn arrow. Results show in the game's notice popup.
/// All of this runs on the UI thread.
/// </summary>
internal static class LootButtonUI
{
    private const double ButtonWidth = 46;   // fits the 50 px gap
    private const double ButtonHeight = 46;
    private const double Gap = 8;
    private const string StackName = "SE2LootAll_Buttons";

    private static bool _loggedInject;

    public static void Inject(GridInventory view)
    {
        // GridInventory.Content = Grid { TextBlock "no connection", Grid(3 columns) { left list, right list } }
        var panels = (view.Content as Grid)?.Children.OfType<Grid>()
            .FirstOrDefault(g => g.ColumnDefinitions.Count == 3 && g.Children.OfType<InventoryList>().Count() == 2);
        if (panels == null)
        {
            Log.Write("LootButton: inventory screen layout not as expected; buttons not added.");
            return;
        }
        // OnLoaded fires every time the screen opens: add the buttons only once per view.
        if (panels.Children.Any(c => c is StackPanel { Name: StackName }))
            return;

        var loot = MakeButton("M 1,10 L 9,2 L 9,7 L 19,7 L 19,13 L 9,13 L 9,18 Z", ButtonHeight * 2 + Gap,
            "Loot all: move everything from this container and every inventory connected to it into your inventory.\nShift+F on a container or backpack loots just that one.");
        var deposit = MakeButton("M 19,10 L 11,2 L 11,7 L 1,7 L 1,13 L 11,13 L 11,18 Z", ButtonHeight * 2 + Gap,
            "Deposit all: move everything in your inventories into this container (then into the inventories connected to it).");
        loot.Click += (_, _) => Hooks.LootButton.Run(() => OnClick(view, false, loot, deposit));
        deposit.Click += (_, _) => Hooks.LootButton.Run(() => OnClick(view, true, loot, deposit));

        var stack = new StackPanel
        {
            Name = StackName,
            Orientation = Orientation.Vertical,
            Spacing = Gap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stack.Children.Add(loot);
        stack.Children.Add(deposit);
        Grid.SetColumn(stack, 1);
        panels.Children.Add(stack);

        if (!_loggedInject)
        {
            _loggedInject = true;
            Log.Write("LootButton: loot/deposit buttons added between the inventory panels (first time).");
        }
    }

    private static Button MakeButton(string arrow, double height, string tip)
    {
        // The arrow is drawn here, in the light grey of the game's icons and brighter on hover. The
        // game's own icons are loaded per screen on demand and don't resolve for an injected control.
        var iconFill = new SolidColorBrush(Color.FromRgb(196, 210, 216));
        var iconHover = new SolidColorBrush(Color.FromRgb(255, 255, 255));
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(arrow),
            Fill = iconFill,
            Stretch = Stretch.Uniform,
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Button
        {
            Content = icon,
            // Local values win over the style's size, so the button fits the 50 px gap.
            Width = ButtonWidth,
            Height = height,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        // Same classes as the hide-empty button: the thin light outline and hover/pressed look.
        button.Classes.Add("SmallButton");
        button.Classes.Add("ShowHideEmptyButton");
        button.PointerEntered += (_, _) => icon.Fill = iconHover;
        button.PointerExited += (_, _) => icon.Fill = iconFill;
        ToolTip.SetTip(button, tip);
        return button;
    }

    private static void OnClick(GridInventory view, bool deposit, Button loot, Button depositButton)
    {
        if (view.DataContext is not GridInventoryViewModel screen
            || Hooks.GridInventoryInteraction?.GetValue(screen) is not TerminalInventoryInteraction interaction)
        {
            Notify.Post("Open a container first.");
            return;
        }
        var client = Sessions.Client;
        var terminal = client?.SessionComponents.Components.OfType<StreamedInventorySessionComponent>().FirstOrDefault();
        if (terminal == null)
        {
            Notify.Post("Can't loot: inventory service not found.");
            return;
        }

        var info = interaction.InteractionInfo;
        var interacted = info.InteractedEntity.Value;
        var interactor = info.InteractorEntity.Value;

        // Storage side: what the right panel currently shows that you could also reach by hand - the
        // container you opened, plus every inventory the game marks as connected to it (the conveyor
        // network when opened from a port, drill, generator...). The panel's own filters apply. The
        // opened container goes first, so deposits fill it before anything connected.
        var shown = screen.RightInventory.InventoryContainers
            .OrderBy(c => interacted != null && c.Entity == interacted ? 0 : 1)
            .ToList();
        var storage = new List<InventoryModel>();
        foreach (var c in shown)
        {
            bool opened = interacted != null && c.Entity == interacted;
            foreach (var inv in c.Inventories)
                if (opened || inv.Model.IsConnected)
                    storage.Add(inv.Model);
        }

        // Player side: your character's inventories on the left.
        var left = screen.LeftInventory.InventoryContainers.Where(c => c.IsCharacter).ToList();
        var mine = left.Where(c => interactor != null && c.Entity == interactor).ToList();
        var player = (mine.Count > 0 ? mine : left).SelectMany(c => c.Inventories).Select(i => i.Model).ToList();

        Log.Write($"{(deposit ? "DepositButton" : "LootButton")}: {storage.Count} storage inventories from {shown.Count} shown containers, {player.Count} player inventories.");
        if (storage.Count == 0) { Notify.Post(deposit ? "No storage to deposit into here." : "Nothing to loot here."); return; }
        if (player.Count == 0) { Notify.Post("Select your character in the left panel first."); return; }
        if (!LootCore.TryBegin()) return;

        loot.IsEnabled = depositButton.IsEnabled = false;
        var sources = deposit ? player : storage;
        var targets = deposit ? storage : player;
        KTaskExtensions.SkipWait(RunAsync(terminal, info, sources, targets, deposit, loot, depositButton));
    }

    private static async KTask RunAsync(StreamedInventorySessionComponent terminal, InteractionInfo info,
        List<InventoryModel> sources, List<InventoryModel> targets, bool deposit, Button loot, Button depositButton)
    {
        try
        {
            await KTask.SetLifetime(terminal);
            var result = await LootCore.LootAsync(terminal, terminal, info, sources, targets, deposit);
            Notify.Post(result.Describe());
        }
        catch (Exception ex)
        {
            Log.Write($"{(deposit ? "Deposit" : "Loot")} button failed: {ex}");
            Notify.Post(deposit ? "Deposit failed (see log)." : "Loot failed (see log).");
        }
        finally
        {
            LootCore.End();
            Dispatcher.UIThread.Post(() => loot.IsEnabled = depositButton.IsEnabled = true);
        }
    }
}
