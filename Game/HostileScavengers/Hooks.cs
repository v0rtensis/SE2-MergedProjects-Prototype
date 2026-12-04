using System.Reflection;
using Keen.Game2.Simulation.GameSystems.Encounters.CargoShips;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Damage;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Localization;
using SE2Core;

namespace SE2HostileScavengers.Game;

/// <summary>
/// Features (one per thing the player notices) and every game hook each needs.
/// - Raids:      schedule, spawn the ship 10 km out, fly it in, hold, leave (server scene tick).
/// - Messages:   the scavengers' lines as on-screen notifications (SE2 4.0 has no chat).
/// - FullyBuilt: the ship arrives fully built in survival.
/// - GameShips:  the game's own cargo/patrol encounter ships as templates.
/// - Crew:       8-10 hostile NPCs with grinders board the base and grind it; loot drops on death.
/// - Pilot:      an NPC sits in the ship's cockpit.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Raids = null!, Messages = null!, FullyBuilt = null!, GameShips = null!, WeaponHits = null!, Marker = null!, Crew = null!, Pilot = null!;

    public static PropertyInfo? HostileIdentityProp;
    public static FieldInfo? CargoPostProcessorField, AntennaMarkersField;

    public static void Declare()
    {
        Raids = Feature.Define("Scavenger raids", f =>
        {
            f.Prefix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPrefix));
            HostileIdentityProp = f.NeedProperty(typeof(IdentitiesSessionComponent), "HostileNPCIdentity");
        });

        Messages = Feature.Define("Scavenger messages", f =>
        {
            f.Prefix(typeof(TextManager), "GetText", typeof(Hooks), nameof(GetTextPrefix),
                pick: m => m.IsPublic && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(LocKey),
                allOverloads: true);
        });

        FullyBuilt = Feature.Define("Scavenger ship arrives fully built", f =>
        {
            f.Prefix(typeof(CubeBlockObjectBuilder), "SetInitialSurvivalBuildProgress", typeof(Hooks), nameof(SurvivalBuildProgressPrefix));
            f.Prefix(typeof(CubeBlockComponent), "Init", typeof(Hooks), nameof(BlockInitPrefix),
                pick: m => m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(CubeBlockObjectBuilder));
        }, Raids);

        GameShips = Feature.Define("Game's own ships as templates", f =>
        {
            // The game builds cargo ships with a post-processor service only its cargo system holds.
            CargoPostProcessorField = f.NeedField(typeof(CargoShipEncounterSessionComponent), "_encounterPostProcessor");
        }, Raids);

        WeaponHits = Feature.Define("Ship damage counts only from weapons", f =>
        {
            // Projectiles and explosions only: plain DealDamage also fires for collisions.
            f.Postfix(typeof(GridHitReceiverComponent), "TryReceiveProjectileHit", typeof(Hooks), nameof(ProjectileHitPostfix));
            f.Postfix(typeof(GridHitReceiverComponent), "ReceiveExplosionHit", typeof(Hooks), nameof(ExplosionHitPostfix));
        }, Raids);

        Marker = Feature.Define("Raider name and red HUD marker", f =>
        {
            AntennaMarkersField = f.NeedField(typeof(Keen.Game2.Simulation.GameSystems.Antennas.AntennaMarkersSessionComponent), "_markers");
        }, Raids);

        Crew = Feature.Define("Boarding crew with grinders", _ => { }, Raids);
        Pilot = Feature.Define("NPC pilot in the cockpit", _ => { }, Raids);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump): client-side work.</summary>
    public static void Tick()
    {
        ScavengerConfig.Poll();
        Raids.Run(ScavClient.Tick);
        Messages.Run(ScavClient.FlushMessages);
    }

    /// <summary>Every scene tick, client and server. Only the server scene drives the raid.</summary>
    private static void SceneTickPrefix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(__instance, server.Scene))
            return;
        ScavServer.Tick(server);
    }

    private static bool GetTextPrefix(LocKey textId, ref string __result)
    {
        if (!ScavClient.TryGetText(textId, out var text))
            return true;
        __result = text;
        return false;
    }

    private static void ProjectileHitPostfix(GridHitReceiverComponent __instance, Vector3D? __result)
    {
        if (__result != null) ScavServer.OnWeaponHit(__instance.Entity);
    }

    private static void ExplosionHitPostfix(GridHitReceiverComponent __instance) => ScavServer.OnWeaponHit(__instance.Entity);

    /// <summary>
    /// True while the ship is being spawned (all threads: blocks are created on workers). For the
    /// game's cargo ships this lasts from the placeholder's spawn until its grids appear (about a
    /// second), because the placeholder creates the real grids later. Trade-off: a block anyone else
    /// creates in that window is also born complete.
    /// </summary>
    public static volatile bool SpawningShip;
    public static int BlocksForcedComplete, SurvivalResetsSkipped;

    private static bool SurvivalBuildProgressPrefix()
    {
        if (!SpawningShip) return true;
        Interlocked.Increment(ref SurvivalResetsSkipped);
        return false;
    }

    private static void BlockInitPrefix(CubeBlockObjectBuilder ob)
    {
        if (!SpawningShip || ob == null)
            return;
        if (ob.BuildProgress < 1f || ob.HealthIntegrity < 1f)
        {
            ob.BuildProgress = 1f;
            ob.HealthIntegrity = 1f;
            Interlocked.Increment(ref BlocksForcedComplete);
        }
    }
}
