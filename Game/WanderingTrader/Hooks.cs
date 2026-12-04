using System.Reflection;
using Keen.Game2.Simulation.GameSystems.Economy;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Damage;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Localization;
using SE2Core;

namespace SE2WanderingTrader.Game;

/// <summary>
/// Features (one per thing the player notices) and every game hook each needs.
/// - Visits:   spawns the "Trade Ship" blueprint near a friendly antenna, circles, leaves (server tick).
/// - Messages: the trader's lines as on-screen notifications (SE2 4.0 has no chat).
/// - Stock:    random wares + its own credits in the ship's Trade Terminal.
/// - Flee:     damage to the ship makes it leave at once.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Visits = null!, Messages = null!, Stock = null!, Flee = null!;

    // Private game members, resolved and checked up front by the features.
    public static PropertyInfo? NpcIdentityProp;
    public static FieldInfo? TraderBaseStock, TraderInventory, TraderCurrentCredits;
    public static MethodBase? TraderModifyCredits;

    public static void Declare()
    {
        Visits = Feature.Define("Trader visits", f =>
        {
            f.Prefix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPrefix));
            NpcIdentityProp = f.NeedProperty(typeof(IdentitiesSessionComponent), "NPCIdentity");
        });

        Messages = Feature.Define("Trader messages", f =>
        {
            f.Prefix(typeof(TextManager), "GetText", typeof(Hooks), nameof(GetTextPrefix),
                pick: m => m.IsPublic && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(LocKey),
                allOverloads: true);
        });

        Stock = Feature.Define("Trader stock and credits", f =>
        {
            TraderBaseStock = f.NeedField(typeof(TraderComponent), "_baseStock");
            TraderInventory = f.NeedField(typeof(TraderComponent), "_inventory");
            TraderCurrentCredits = f.NeedField(typeof(TraderComponent), "_currentCredits");
            TraderModifyCredits = f.NeedMethod(typeof(TraderComponent), "ModifyCredits");
        }, Visits);

        Flee = Feature.Define("Trader flees when attacked", f =>
        {
            // Only weapon hits count as an attack: projectiles and explosions. Plain DealDamage also
            // fires for collisions (an asteroid bump made it flee), so it is no longer used.
            f.Postfix(typeof(GridHitReceiverComponent), "TryReceiveProjectileHit", typeof(Hooks), nameof(ProjectileHitPostfix));
            f.Postfix(typeof(GridHitReceiverComponent), "ReceiveExplosionHit", typeof(Hooks), nameof(ExplosionHitPostfix));
        }, Visits);

        FullyBuilt = Feature.Define("Trader arrives fully built", f =>
        {
            // In survival the game resets every spawned block to its "initial survival" build progress
            // through this routine. Skip it only while the trader itself is being spawned.
            f.Prefix(typeof(CubeBlockObjectBuilder), "SetInitialSurvivalBuildProgress", typeof(Hooks), nameof(SurvivalBuildProgressPrefix));
            // Every block - armour and detail blocks included, on the main grid and all subgrids -
            // copies BuildProgress/HealthIntegrity from its object builder here when it is created.
            // While the trader spawns, force those to 100% so the blocks are born complete (and the
            // client, which builds its copy from the server's state, sees them complete too).
            f.Prefix(typeof(CubeBlockComponent), "Init", typeof(Hooks), nameof(BlockInitPrefix),
                pick: m => m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(CubeBlockObjectBuilder));
        }, Visits);
    }

    public static int BlocksForcedComplete;

    private static void BlockInitPrefix(CubeBlockObjectBuilder ob)
    {
        if (!SpawningTrader || ob == null)
            return;
        if (ob.BuildProgress < 1f || ob.HealthIntegrity < 1f)
        {
            ob.BuildProgress = 1f;
            ob.HealthIntegrity = 1f;
            Interlocked.Increment(ref BlocksForcedComplete);
        }
    }

    public static Feature FullyBuilt = null!;
    /// <summary>
    /// True only during the trader's own SpawnBundle call (about a second). Deliberately NOT
    /// [ThreadStatic]: the game creates the blocks on worker threads, so a thread-local flag only
    /// caught 3 of 31,890 blocks and the ship arrived half built. Trade-off: a block someone else
    /// creates in that same second is also born complete.
    /// </summary>
    public static volatile bool SpawningTrader;
    public static int SurvivalResetsSkipped;

    private static bool SurvivalBuildProgressPrefix()
    {
        if (!SpawningTrader)
            return true;          // everyone else: unchanged
        Interlocked.Increment(ref SurvivalResetsSkipped);
        return false;             // the trader keeps the blueprint's 100% build progress
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump): client-side work.</summary>
    public static void Tick()
    {
        TraderConfig.Poll();
        Visits.Run(TraderClient.Tick);
        Messages.Run(TraderClient.FlushMessages);
    }

    /// <summary>Every scene tick, client and server. Only the server scene drives the trader.</summary>
    private static void SceneTickPrefix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(__instance, server.Scene))
            return;
        TraderServer.Tick(server);
    }

    /// <summary>Answers the text lookups for the trader's own notification keys; everything else passes through.</summary>
    private static bool GetTextPrefix(LocKey textId, ref string __result)
    {
        if (!TraderClient.TryGetText(textId, out var text))
            return true;
        __result = text;
        return false;
    }

    private static void ProjectileHitPostfix(GridHitReceiverComponent __instance, Vector3D? __result)
    {
        if (__result != null)
            TraderServer.OnWeaponHit(__instance.Entity, "projectile");
    }

    private static void ExplosionHitPostfix(GridHitReceiverComponent __instance)
    {
        TraderServer.OnWeaponHit(__instance.Entity, "explosion");
    }
}
