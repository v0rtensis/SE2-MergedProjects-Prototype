using Keen.Game2.Simulation.GameSystems.Encounters;
using Keen.Game2.Simulation.GameSystems.Encounters.CargoShips;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Definitions;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Serialization;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Utils;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;
using KTaskExtensions = Keen.VRage.Library.Threading.TaskExtensions;

namespace SE2HostileScavengers.Game;

/// <summary>
/// Turns a ship template name into an EntityBundle, server side.
/// - Game ships: the cargo-ship encounter prefabs, generated the way the game's cargo system does it
///   (EncounterBuildContext -> EncounterSessionComponent.GenerateEncounter -> Build().Bundle). Async.
/// - "bp:Name": a blueprint the client side has loaded.
/// One request at a time; the result is picked up by the server tick (DCS thread) and spawned there.
/// </summary>
internal static class ShipFactory
{
    /// <summary>The game's cargo/patrol encounter ships (prefab GUIDs from DefaultCargoShipEncounterSpawnDefinition).</summary>
    public static readonly Dictionary<string, Guid> GameShips = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ArmedRenegadePathfinder"] = Guid.Parse("f8c0082d-750b-4e9d-8886-c4d6dc511c4e"),
        ["ArmedGladius"] = Guid.Parse("3a9d2387-86f4-405c-90dd-63feae963cbf"),
        ["ArmedCentreLineH2"] = Guid.Parse("9c95bcf3-fe59-4ebc-843d-4ecb6fa61d37"),
        ["ArmedCentreLineC"] = Guid.Parse("dd8285f9-8841-454a-bbd8-8997f0090b10"),
        ["UnarmedPathfinder"] = Guid.Parse("57c9cf6b-d639-4352-820e-63cbb574eb0e"),
        ["UnarmedNova35"] = Guid.Parse("553ffc79-7ec5-43d4-84bb-01889d78c7f5"),
    };

    private static volatile bool _busy;
    private static (string Name, EntityBundle Bundle)? _ready;
    private static string? _error;
    private static readonly object Gate = new();

    public static bool Busy => _busy;

    /// <summary>Forget any pending or finished build (abort, world change). A late result is dropped.</summary>
    public static void Reset()
    {
        lock (Gate) { _ready = null; _error = null; _busy = false; _generation++; }
    }
    private static int _generation;

    /// <summary>Take a finished bundle (or the error), if any.</summary>
    public static bool TryTake(out string name, out EntityBundle? bundle, out string? error)
    {
        lock (Gate)
        {
            name = _ready?.Name ?? ""; bundle = _ready?.Bundle; error = _error;
            bool any = _ready != null || _error != null;
            _ready = null; _error = null;
            return any;
        }
    }

    /// <summary>
    /// Start building a ship for <paramref name="template"/>. Returns false (with a reason) if it
    /// can't even start; otherwise poll <see cref="TryTake"/>.
    /// </summary>
    public static bool Request(Session server, string template, WorldTransform anchor, out string why)
    {
        why = "";
        template = template.Trim();
        if (template.StartsWith("bp:", StringComparison.OrdinalIgnoreCase))
        {
            string bp = template.Substring(3).Trim();
            if (ScavClient.Blueprints.TryGetValue(bp, out var b)) { Finish(template, b, null); return true; }
            why = ScavClient.BlueprintFailed.TryGetValue(bp, out var e) ? e
                : ScavClient.IsLoading(bp) ? $"blueprint \"{bp}\" still loading" : $"blueprint \"{bp}\" not loaded";
            return false;
        }

        if (!Hooks.GameShips.On)
        {
            why = "game ship templates are switched off (see log)";
            return false;
        }
        Guid guid;
        if (!GameShips.TryGetValue(template, out guid) && !Guid.TryParse(template, out guid))
        {
            why = $"unknown ship template \"{template}\"";
            return false;
        }
        if (!Singleton<DefinitionManager>.Instance.TryGetDefinition(guid, out Definition? def) || def is not PrefabDefinition prefab)
        {
            why = $"ship prefab {guid} not found in game content";
            return false;
        }
        var cargo = server.SessionComponents.Components.OfType<CargoShipEncounterSessionComponent>().FirstOrDefault();
        var encounters = server.SessionComponents.Components.OfType<EncounterSessionComponent>().FirstOrDefault();
        if (cargo == null || encounters == null)
        {
            why = $"encounter services missing (cargo {(cargo != null)}, encounters {(encounters != null)})";
            return false;
        }
        if (Hooks.CargoPostProcessorField!.GetValue(cargo) is not EncounterPostProcessor post)
        {
            why = "encounter post-processor not available";
            return false;
        }
        var ctx = new EncounterBuildContext(prefab)
        {
            Anchor = anchor,
            Random = new Random(),
            PostProcessor = post,
        };
        _busy = true;
        Log.Write($"Generating game ship \"{template}\" ({guid})...");
        int gen;
        lock (Gate) gen = _generation;
        KTaskExtensions.SkipWait(Generate(encounters, ctx, template, gen));
        return true;
    }

    private static async KTask Generate(EncounterSessionComponent encounters, EncounterBuildContext ctx, string name, int gen)
    {
        try
        {
            await KTask.SetLifetime(encounters);
            await encounters.GenerateEncounter(ctx);
            if (ctx.Exception != null)
            {
                Finish(name, null, $"generation failed: {ctx.Exception.SourceException.Message}", gen);
                return;
            }
            var built = ctx.Build();
            Finish(name, built.Bundle, null, gen);
        }
        catch (Exception ex)
        {
            Log.Write($"Ship generation threw: {ex}");
            Finish(name, null, $"generation threw {ex.GetType().Name}: {ex.Message}", gen);
        }
    }

    private static void Finish(string name, EntityBundle? bundle, string? error, int gen = -1)
    {
        lock (Gate)
        {
            if (gen >= 0 && gen != _generation) { Log.Write($"Dropped a late ship build ({name})."); return; }
            if (bundle != null) _ready = (name, bundle);
            else _error = $"{name}: {error}";
            _busy = false;
        }
    }
}
