using Keen.Game2.Simulation.StreamedUI.Terminal;
using Keen.Game2.Simulation.StreamedUI.Terminal.Inventories;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.Library.Mathematics;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;

namespace SE2LootAll.Game;

/// <summary>
/// Moves every item stack from the source inventories into the target inventories through the
/// game's own streamed-UI transfer (ITerminalInventory.TransferAsync - the same request the
/// inventory screen sends when you drag a stack). The server applies its usual rules: capacity,
/// filters, connectivity, access. Nothing here touches server state directly.
/// </summary>
internal static class LootCore
{
    public sealed class Result
    {
        public int StacksMoved, StacksLeft;
        public bool TargetFull;
        public string? FirstError;
        /// <summary>True when moving from the player into the storage (wording only).</summary>
        public bool Deposit;

        public string Describe()
        {
            string verb = Deposit ? "Deposited" : "Looted";
            if (StacksMoved == 0 && StacksLeft == 0) return Deposit ? "Nothing to deposit." : "Nothing to loot.";
            if (StacksMoved == 0 && TargetFull)
                return Deposit ? "The storage is full - nothing was deposited." : "Your inventory is full - nothing was looted.";
            if (StacksLeft == 0) return $"{verb} {StacksMoved} stack{(StacksMoved == 1 ? "" : "s")}.";
            string why = TargetFull ? (Deposit ? "storage full" : "inventory full") : (FirstError ?? "some items could not be moved");
            return $"{verb} {StacksMoved}, {StacksLeft} left ({why}).";
        }
    }

    /// <summary>Busy flag so double clicks / key repeat don't start two loots at once.</summary>
    private static int _busy;
    private static long _busySince;

    /// <summary>Claim the looter. A loot that never finished (e.g. a transfer that hung) is taken over after 15 s.</summary>
    public static bool TryBegin()
    {
        long now = Environment.TickCount64;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            if (now - Interlocked.Read(ref _busySince) < 15000)
                return false;
            Log.Write("Loot: previous loot never finished; starting a new one.");
        }
        Interlocked.Exchange(ref _busySince, now);
        return true;
    }

    public static void End() => Interlocked.Exchange(ref _busy, 0);

    public static async Keen.VRage.Library.Threading.Task<Result> LootAsync(object lifetime, ITerminalInventory terminal, InteractionInfo info, List<InventoryModel> sources, List<InventoryModel> targets, bool deposit = false)
    {
        // Every Keen async method must declare its own lifetime, or its first await throws.
        await KTask.SetLifetime(lifetime);
        var result = new Result { Deposit = deposit };

        // Up front: if every target inventory is already full by mass, say so instead of trying.
        int stacksWaiting = sources.Sum(s => s.Items.Count(i => i.Amount > 0));
        if (stacksWaiting > 0 && targets.All(t => t.MaxMass > 0 && t.Mass >= t.MaxMass))
        {
            result.TargetFull = true;
            result.StacksLeft = stacksWaiting;
            Log.Write($"Loot: inventory already full ({stacksWaiting} stacks waiting).");
            return result;
        }

        foreach (var source in sources)
        {
            int count = source.Items.Count(i => i.Amount > 0);
            if (count > 0)
                Log.Write($"Loot: source \"{source.DisplayName}\" has {count} stack(s).");
            if (count == 0)
                continue;
            // Item models are rebuilt by the server after every transfer, so never work from a
            // snapshot: each round takes the first stack still in the LIVE list. A request made with
            // a model that went stale is skipped by the server (SkipNetworkStoryException) - wait for
            // the list to refresh and try again. Stacks that can't move are remembered and passed over.
            var givenUp = new List<InventoryItemModel>();
            int staleRetries = 0;
            for (int round = 0; round < 500; round++)
            {
                var item = source.Items.FirstOrDefault(i => i.Amount > 0 && !givenUp.Any(g => g.Definition == i.Definition && g.Amount == i.Amount));
                if (item == null)
                    break;

                FixedPoint remaining = item.Amount;
                bool stale = false;
                foreach (var target in targets)
                {
                    if (remaining <= 0)
                        break;
                    if (!target.IsCompatibleWithItem(item.Definition))
                        continue;
                    try
                    {
                        var (reason, moved, _) = await terminal.TransferAsync(item, target, info, remaining, null);
                        remaining -= moved;
                        if (reason is ItemTransferResult.ErrorFull or ItemTransferResult.ErrorFit)
                            result.TargetFull = true;
                        else if (reason != ItemTransferResult.Success && result.FirstError == null)
                            result.FirstError = reason.ToString();
                    }
                    catch (Exception ex) when (ex.GetType().Name == "SkipNetworkStoryException")
                    {
                        stale = true;
                        break;
                    }
                }

                if (stale || remaining < item.Amount)
                {
                    // Something changed (or our model was stale): let the list catch up before the next round.
                    if (stale && ++staleRetries > 20)
                    {
                        result.FirstError ??= "the container kept changing";
                        break;
                    }
                    if (!stale)
                    {
                        if (remaining <= 0) result.StacksMoved++;
                        else { result.StacksLeft++; givenUp.Add(item); }
                    }
                    await WaitForChange(lifetime, source, item);
                    continue;
                }

                // Nothing moved at all: give up on this stack and go on with the others.
                result.StacksLeft++;
                givenUp.Add(item);
            }
        }
        Log.Write($"Loot: {result.StacksMoved} moved, {result.StacksLeft} left, full={result.TargetFull}, error={result.FirstError ?? "-"}");
        return result;
    }

    /// <summary>Wait (up to ~1 s) until the stack we just touched is gone or changed in the live list.</summary>
    private static async KTask WaitForChange(object lifetime, InventoryModel source, InventoryItemModel item)
    {
        await KTask.SetLifetime(lifetime);
        FixedPoint before = item.Amount;
        for (int i = 0; i < 20; i++)
        {
            await KTask.Delay(TimeSpan.FromMilliseconds(50));
            if (!source.Items.Contains(item) || item.Amount != before)
                return;
        }
    }
}
