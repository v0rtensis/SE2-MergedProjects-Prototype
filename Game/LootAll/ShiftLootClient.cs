using Keen.Game2.Simulation.StreamedUI.Terminal;
using Keen.Game2.Simulation.StreamedUI.Terminal.Inventories;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Multiplayer.Sessions;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;
using KTaskExtensions = Keen.VRage.Library.Threading.TaskExtensions;

namespace SE2LootAll.Game;

/// <summary>
/// Shift+F: loot the highlighted container/backpack without opening the screen. Does what the
/// inventory screen does when it opens (attach the streamed inventory lists for the player and for
/// the target's root, resolve which container belongs to the target), then hands the inventories to
/// LootCore and detaches again.
/// </summary>
internal static class ShiftLootClient
{
    /// <summary>
    /// Does the target hold an inventory? Client entities don't carry InventoryComponent, so ask the
    /// SERVER composition through the replication mapping - the same check the inventory screen uses
    /// to spot traders. Unsure = false (the game then opens its screen as usual).
    /// </summary>
    public static bool HasInventory(Entity target, bool isContainerAction)
    {
        try
        {
            if (isContainerAction)
                return true; // backpacks / floating containers: their use action opens the Inventory panel
            var client = Sessions.Client;
            var mapping = client == null ? null : Find<IReplicationMapping>(client);
            if (mapping == null)
            {
                Log.Write("ShiftLoot: replication mapping service not found on the client session.");
                return false;
            }
            // Production blocks (O2/H2 generator, reactor, refinery...) carry specialised inventory
            // components, so accept anything that IS or DERIVES FROM InventoryComponent.
            var composite = mapping.GetServerComposite(target.GetComposition());
            bool has = composite.Types.Any(t => t != null && typeof(InventoryComponent).IsAssignableFrom(t));
            if (!has)
                Log.Write($"ShiftLoot: {target.DebugName} has no inventory component; types: {string.Join(", ", composite.Types.Select(t => t?.Name))}");
            return has;
        }
        catch (Exception ex)
        {
            Log.Write($"ShiftLoot: inventory check failed: {ex.Message}");
            return false;
        }
    }

    public static void Start(Entity target, Entity interactor)
    {
        if (!LootCore.TryBegin())
            return;
        try
        {
            Log.Write($"Shift+F loot on {target.DebugName}.");
            KTaskExtensions.SkipWait(RunAsync(target, interactor));
        }
        catch (Exception ex)
        {
            LootCore.End();
            Log.Write($"Shift+F loot could not start: {ex}");
        }
    }

    private static T? Find<T>(Session session) where T : class =>
        session.SessionComponents.Components.OfType<T>().FirstOrDefault();

    private static async KTask RunAsync(Entity target, Entity interactor)
    {
        InventoryListModel? mine = null, theirs = null;
        try
        {
            var client = Sessions.Client;
            var terminal = client == null ? null : Find<StreamedInventorySessionComponent>(client);
            var replication = client == null ? null : Find<IEntityReplication>(client);
            if (terminal == null || replication == null)
            {
                Notify.Post("Can't loot: inventory service not found (see log).");
                Log.Write($"ShiftLoot: terminal={terminal != null} replication={replication != null}");
                return;
            }
            await KTask.SetLifetime(terminal);

            var info = new InteractionInfo { InteractedEntity = target, InteractorEntity = interactor };
            Entity root = target.TryGet<CubeBlockComponent>()?.Grid.Entity ?? target;
            mine = await InventoryListModel.CreateAsync(terminal, interactor, terminal, info);
            theirs = await InventoryListModel.CreateAsync(terminal, root, terminal, info);

            // Containers stream in a moment after the list attaches; resolve each to its client entity.
            List<InventoryModel> sources = new(), targets = new();
            var resolved = new Dictionary<InventoryContainerModel, Entity?>();
            for (int attempt = 0; attempt < 30 && (sources.Count == 0 || targets.Count == 0); attempt++)
            {
                if (attempt > 0)
                    await KTask.Delay(TimeSpan.FromMilliseconds(100));
                sources.Clear();
                targets.Clear();
                foreach (var c in theirs.StreamedModel.InventoryContainers.ToList())
                {
                    if (!resolved.TryGetValue(c, out var e))
                        resolved[c] = e = await replication.TryResolveReplicatedEntityAsync(c.EntityId, terminal);
                    if (e != null && e == target)
                        sources.AddRange(c.Inventories);
                }
                foreach (var c in mine.StreamedModel.InventoryContainers.ToList())
                    targets.AddRange(c.Inventories);
            }

            if (sources.Count == 0)
            {
                Notify.Post("Nothing to loot here.");
                return;
            }
            if (targets.Count == 0)
            {
                Notify.Post("Can't loot: your inventory didn't load.");
                return;
            }
            // Give item lists one more beat to fill in.
            await KTask.Delay(TimeSpan.FromMilliseconds(150));
            var result = await LootCore.LootAsync(terminal, terminal, info, sources, targets);
            Notify.Post(result.Describe());
        }
        catch (Exception ex)
        {
            Log.Write($"Shift+F loot failed: {ex}");
            Notify.Post("Loot failed (see log).");
        }
        finally
        {
            try { mine?.Dispose(); } catch { }
            try { theirs?.Dispose(); } catch { }
            LootCore.End();
        }
    }
}
