using System.Diagnostics;
using Keen.Game2.Simulation.GameSystems.Antennas;
using Keen.Game2.Simulation.GameSystems.Economy;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.Utils;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Damage;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Utils;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.DCS.Builders;
using Keen.VRage.Core.Game.Extensions;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.Physics.Data;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Library.Utils.Cloning;
using Keen.VRage.DCS.Serialization;
using Keen.Game2.Simulation.GameSystems.TrashRemoval;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Storage;
using SE2Core;

namespace SE2WanderingTrader.Game;

/// <summary>
/// Server-side half, run from the server scene's Tick prefix (single player: the in-process server
/// thread). Finds a friendly antenna, spawns the blueprint owned by the neutral NPC identity, drives
/// its rigid body each tick, stocks its Trade Terminal, and removes it when it has left.
/// </summary>
internal static class TraderServer
{
    private static readonly TraderBrain Brain = new() { Say = SayLocal, Trace = Log.Write };

    /// <summary>
    /// True while no player is within FarVisitDistance of the trader: its "local chat" lines are then
    /// only logged, since nobody is close enough to hear them.
    /// </summary>
    private static bool _remote;

    private static void SayLocal(string line)
    {
        if (_remote) Log.Write($"(out of earshot) {line}");
        else TraderClient.Post(line);
    }
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Random Rng = new();

    private static Session? _session;
    private static Entity? _ship;
    /// <summary>Immutable snapshot, swapped whole (the damage hook may read it from another thread).</summary>
    private static volatile HashSet<Entity> _shipGrids = new();
    private static double _lastTick, _lastLogic, _stockAt = double.NaN, _cleanupAt = double.NaN, _recheckAt = double.NaN;
    private static bool _manualSummon, _firstTickLogged;
    private static volatile bool _attacked;
    private static TraderPhase _prevPhase;
    private static string _waresLine = "";

    public static void Tick(Session server) => Hooks.Visits.Run(() => TickImpl(server));

    private static void TickImpl(Session server)
    {
        double now = Clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastTick, 0.001, 0.1);
        _lastTick = now;
        if (!_firstTickLogged)
        {
            _firstTickLogged = true;
            Log.Write($"Server tick hooked (DCS thread: {server.Scene.IsCurrentThreadDCS()}).");
        }

        if (!ReferenceEquals(server, _session))
        {
            _session = server;
            _ship = null;
            _shipGrids = new();
            Pins.Clear(); // pins belonged to the old session's trash removal
            if (Brain.Phase != TraderPhase.Idle)
                Brain.Abort("world changed");
            ResetVisitState();
            _cleanupAt = now + 30; // grids stream in for a while after load
            // Keys pressed in the menu or while loading don't summon a trader into the new world.
            Interlocked.Exchange(ref TraderClient.SummonRequests, 0);
            Interlocked.Exchange(ref TraderClient.DismissRequests, 0);
        }

        // Keys (read on the client side, consumed here).
        if (Interlocked.Exchange(ref TraderClient.SummonRequests, 0) > 0)
        {
            if (!TraderConfig.Current.Enabled) TraderClient.Post("(plugin) Wandering Trader is disabled in WanderingTrader.json.");
            else if (Brain.Phase == TraderPhase.Idle) { _manualSummon = true; Brain.SummonNow(); Log.Write("Summon key."); }
            else TraderClient.Post("I'm already on my way, friend!");
        }
        if (Interlocked.Exchange(ref TraderClient.DismissRequests, 0) > 0)
            Brain.Dismiss();

        // Driving runs every tick; decisions a few times a second.
        if (_ship != null && Brain.Phase is not TraderPhase.Idle and not TraderPhase.Spawning)
            Drive(server, dt);

        if (now - _lastLogic < 0.25)
            return;
        _lastLogic = now;

        if (!double.IsNaN(_cleanupAt) && now >= _cleanupAt)
        {
            _cleanupAt = double.NaN;
            RemoveLeftovers(server);
        }

        if (_ship != null && !IsAlive(_ship))
        {
            Log.Write("Trader ship is gone (destroyed, ground down or removed).");
            Despawn(server, "ship gone");
        }

        if (_ship != null && Brain.Phase is TraderPhase.Approaching or TraderPhase.Visiting)
            Brain.PlayerNear = IsPlayerNear(server);
        else
            Brain.PlayerNear = false;

        if (_ship != null)
        {
            UpdateEarshot(server);
            RefreshObstacles(server);
        }

        if (_attacked)
        {
            _attacked = false;
            Brain.Attacked();
        }

        if (Brain.Clock(now) && _ship == null)
            StartVisit(server, now);

        if (_ship != null && !double.IsNaN(_stockAt) && now >= _stockAt)
        {
            _stockAt = double.NaN;
            CompleteBlocks();
            _recheckAt = now + 10;
            Hooks.Stock.Run(() => SetupStock(server));
        }

        // Second pass: shows whether the server still sees the blocks as built a little later
        // (the player reported "partly complete" after the first pass said all were completed).
        if (_ship != null && !double.IsNaN(_recheckAt) && now >= _recheckAt)
        {
            _recheckAt = double.NaN;
            CompleteBlocks();
        }

        if (Brain.Phase == TraderPhase.Visiting && _prevPhase != TraderPhase.Visiting && _waresLine.Length > 0)
            SayLocal(_waresLine);
        _prevPhase = Brain.Phase;
    }

    // ---------------------------------------------------------------- visit start

    private static void StartVisit(Session server, double now)
    {
        var picked = TraderClient.PickBundle(Rng);
        if (picked == null)
        {
            var error = TraderClient.BundleError;
            if (error != null)
            {
                if (_manualSummon) TraderClient.Post($"(plugin) {error}");
                _manualSummon = false;
                Brain.Abort(error);
            }
            return; // still loading; try again next logic tick
        }
        var (shipName, bundle) = picked.Value;
        _shipName = shipName;

        if (!FindBase(server, out var basePos, out var up, out string baseName))
        {
            if (_manualSummon) TraderClient.Post("(plugin) No friendly signal found - build an antenna on one of your grids.");
            _manualSummon = false;
            Brain.Abort("no player-owned grid with an antenna");
            return;
        }
        _manualSummon = false;

        // Know the neighbourhood before picking a spawn point, and how big the base is.
        Brain.Obstacles = GatherObstacles(server, basePos, TraderConfig.Current.SpawnDistance + 1500);
        Brain.BaseRadius = _baseEntity != null && TryGridSphere(_baseEntity, out _, out var baseR) ? baseR : 0;
        _lastObstacleScan = now;
        Log.Write($"Obstacles around base: {Brain.Obstacles.Count}; base radius {Brain.BaseRadius:0} m.");
        var spawnPos = Brain.BeginVisit(basePos, up);
        Log.Write($"Visit: ship \"{_shipName}\", base \"{baseName}\" at {basePos}, up {up}; spawning at {spawnPos} ({TraderBrain.Len(spawnPos - basePos):0} m out).");

        // A base far from every player: tell them where, then keep the trader's chatter out of earshot.
        double playerDist = NearestPlayerDistance(server, basePos);
        _remote = playerDist > TraderConfig.Current.FarVisitDistance;
        _lastEarshotCheck = now;
        if (_remote)
        {
            string place = DescribePlace(server, basePos);
            string km = playerDist == double.MaxValue ? "?" : (playerDist / 1000).ToString("0.0");
            string line = Brain.Pick(TraderConfig.Current.RemoteVisitLines)
                .Replace("{base}", baseName).Replace("{place}", place).Replace("{km}", km).Replace("  ", " ");
            Log.Write($"Remote visit ({km} km from nearest player), {place}.");
            TraderClient.Post(line);
        }
        try
        {
            _ship = Spawn(server, bundle, spawnPos, basePos - spawnPos, up);
        }
        catch (Exception ex)
        {
            Log.Write($"Spawn failed: {ex}");
            _ship = null;
            CloseShipGrids(server); // don't leave a half-set-up ship behind
        }
        if (_ship == null)
        {
            Brain.Abort("spawn failed");
            return;
        }
        Brain.Spawned();
        _stockAt = now + 3;
        _waresLine = "";
    }

    /// <summary>A grid owned by a player identity with at least one antenna block. Random pick if several.</summary>
    private static bool FindBase(Session server, out Vector3D pos, out Vector3D up, out string name)
    {
        pos = default; up = default; name = "";
        var identities = server.Get<IdentitiesSessionComponent>();
        var candidates = new List<CubeGridComponent>();
        var sw = Stopwatch.StartNew();
        int scanned = 0, friendlyGrids = 0;
        var diag = new List<string>();
        foreach (var gridEntity in server.GetEntitiesOfType<CubeGridComponent>())
        {
            var grid = gridEntity.TryGet<CubeGridComponent>();
            // Top-level grids only: subgrids are covered by includeSubgrids below (no double visit).
            if (grid == null || _shipGrids.Contains(gridEntity) || !ReferenceEquals(gridEntity.GetTopLevelParent(), gridEntity))
                continue;
            scanned++;
            // Ownership lives on the top-level grid entity (as IdentitiesSessionComponent.GetOwnerOf does).
            var owner = OwnerOf(gridEntity);
            bool friendly = identities.IsPlayerIdentity(owner) || (owner.IsValid() && !identities.IsNPC(owner));
            if (!friendly)
                continue;
            bool antenna = false;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                if (antenna) return;
                foreach (var c in b.Entity.Components)
                    if (c is AntennaComponent) { antenna = true; break; }
            }, includeSubgrids: true);
            friendlyGrids++;
            if (antenna)
                candidates.Add(grid);
            if (diag.Count < 8)
                diag.Add($"\"{grid.DisplayName}\" owner {owner} antenna={antenna}");
        }
        Log.Write($"Friendly signals found: {candidates.Count} (grids {scanned}, friendly {friendlyGrids}, scan {sw.ElapsedMilliseconds} ms). {string.Join("; ", diag)}");
        if (candidates.Count == 0)
            return false;

        var pick = candidates[Rng.Next(candidates.Count)];
        _baseEntity = pick.Entity;
        var wt = pick.Entity.Data.GetWorldTransform();
        pos = wt.Position;
        name = pick.DisplayName.ToString();
        // "Up" = away from gravity at the base, else the base grid's own up (space).
        Vector3D g = default;
        if (pick.Entity.Data.TryGet<GravityEffectData>(out var grav))
            g = ToD(grav.GravitySum);
        if (TraderBrain.Len(g) > 0.5)
            up = TraderBrain.Norm(g * -1);
        else
            up = TraderBrain.Norm(ToD(Vector3.Transform(Vector3.UnitY, wt.Orientation)));
        return true;
    }

    private static Entity? Spawn(Session server, EntityBundle source, Vector3D pos, Vector3D facing, Vector3D up)
    {
        // A plain DeepClone shares the source's Entity stubs, so every spawn would reuse the same
        // entities ("You can initialize only Entity Stubs!" on the 2nd visit). EntityCloningContext
        // gives each clone fresh stubs, remapping cross-references between the grids.
        var ctx = new CloningContext(new EntityCloningContext());
        var bundle = source.DeepClone(ref ctx);
        var root = bundle.RootBuilders[0];
        bundle.TransformInvBundle(root.OB<WorldTransformComponent, WorldTransformComponentObjectBuilder>().Transform);
        var flatFacing = facing - up * TraderBrain.Dot(facing, up);
        var rot = Quaternion.CreateFromForwardUp(ToF(TraderBrain.Norm(flatFacing)), ToF(up));
        bundle.TransformBundle(new WorldTransform(pos, rot));
        foreach (var r in bundle.RootBuilders)
        {
            ref var phys = ref r.OB<GridPhysicsComponent, GridPhysicsObjectBuilder>();
            phys.LinearVelocity = default;
            phys.AngularVelocity = default;
            phys.MotionType = BodyArgs.Motion.Dynamic;
        }

        // In survival the blueprint comes in with each block at its "initial survival" build progress
        // (CubeBlockObjectBuilder.BuildProgress is [RestoreInSurvival]) - i.e. frames to weld up.
        // The trader arrives fully built.
        int blocks = 0, raised = 0;
        float minBefore = 1f;
        foreach (var eob in bundle.Builders)
        {
            var cb = eob.TryGetOB<CubeBlockComponent, CubeBlockObjectBuilder>();
            if (cb == null) continue;
            blocks++;
            if (cb.BuildProgress < 1f || cb.HealthIntegrity < 1f)
            {
                raised++;
                minBefore = Math.Min(minBefore, cb.BuildProgress);
                cb.BuildProgress = 1f;
                cb.HealthIntegrity = 1f;
            }
        }
        Log.Write($"Build state: {raised} of {blocks} block(s) raised to fully built (lowest was {minBefore:P0}).");

        var npc = (IdentityId)Hooks.NpcIdentityProp!.GetValue(null)!;
        server.Get<IGameMode>().PrepareForSpawn(npc, ref bundle);
        if (bundle == null)
            throw new InvalidOperationException("PrepareForSpawn returned no bundle");
        Entity[] entities;
        Hooks.SurvivalResetsSkipped = 0;
        Hooks.BlocksForcedComplete = 0;
        Hooks.SpawningTrader = true;
        try { entities = server.Get<IEntitySpawner>().SpawnBundle(bundle); }
        finally { Hooks.SpawningTrader = false; }
        Log.Write($"During spawn: {Hooks.BlocksForcedComplete} block(s) created fully built (forced), {Hooks.SurvivalResetsSkipped} survival reset(s) skipped.");

        var grids = new HashSet<Entity>();
        Entity? rootGrid = null;
        foreach (var e in entities)
        {
            if (e.TryGet<CubeGridComponent>() == null)
                continue;
            rootGrid ??= e;
            grids.Add(e);
        }
        _shipGrids = grids;
        Log.Write($"Spawned {entities.Length} entities, {grids.Count} grid(s), owner NPC {npc}.");
        PinGrids(server, grids);
        if (rootGrid != null)
        {
            // GridPhysicsComponent has no default tag: TryGet<T> would throw, so scan.
            foreach (var c in rootGrid.Components)
                if (c is GridPhysicsComponent gp) { gp.SetAlwaysActive(true); break; }
        }
        return rootGrid;
    }

    // ---------------------------------------------------------------- flight

    private static void Drive(Session server, double dt)
    {
        // The game can re-parent the spawned grids shortly after spawning (connectors, rotors and the
        // like), so the grid we kept may stop being the top of the ship. Re-resolve it every tick and
        // tolerate a few bad ticks instead of throwing (5 throws switch the whole feature off).
        if (!TryResolveShip(out var ship, out var wt))
        {
            if (++_badTicks == 1)
                Log.Write("Trader ship transform unreadable; re-resolving.");
            if (_badTicks > 120) // ~2 s at 60 Hz
                Despawn(server, "ship transform lost");
            return;
        }
        if (_badTicks > 0)
        {
            Log.Write($"Trader ship transform back after {_badTicks} tick(s) (root \"{ship.TryGet<CubeGridComponent>()?.DisplayName}\").");
            _badTicks = 0;
        }
        if (!Brain.Steer(wt.Position, dt, out var vel, out var fwd, out var up))
        {
            Despawn(server, "left the area");
            return;
        }

        // Turn: nose toward the (level) heading, roof toward "up". Small-angle cross-product controller.
        var nose = ToD(Vector3.Transform(NoseAxis(), wt.Orientation));
        var roof = ToD(Vector3.Transform(Vector3.UnitY, wt.Orientation));
        var flat = fwd - up * TraderBrain.Dot(fwd, up);
        Vector3D omega = default;
        if (TraderBrain.Len(flat) > 1e-3)
            omega += TraderBrain.Cross(nose, TraderBrain.Norm(flat));
        omega += TraderBrain.Cross(roof, up);
        omega = TraderBrain.Clamp(omega * TraderConfig.Current.TurnRate, 0.5);

        ref var body = ref ship.Data.GetWritePtr<RigidBodyData>();
        body.LinearVelocity = ToF(vel);
        body.AngularVelocity = ToF(omega);
    }

    /// <summary>
    /// The blueprint data says 100% built, yet in survival the spawned blocks come up unbuilt - the game
    /// resets them somewhere during spawning. So weld every live block up to full here (the same call
    /// a welder uses), and log what we found so we can see the reset happening.
    /// </summary>
    private static void CompleteBlocks()
    {
        int blocks = 0, partial = 0, fixedUp = 0;
        float min = 1f;
        foreach (var e in _shipGrids)
        {
            var grid = e.TryGet<CubeGridComponent>();
            if (grid == null) continue;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                blocks++;
                float before = b.EffectiveBuildProgress;
                if (before >= 0.999f) return;
                partial++;
                min = Math.Min(min, before);
                try
                {
                    for (int i = 0; i < 4 && b.EffectiveBuildProgress < 0.999f; i++)
                        b.ChangeBuildProgress(1f);
                    if (b.EffectiveBuildProgress >= 0.999f) fixedUp++;
                    else if (fixedUp == 0 && partial <= 3)
                        Log.Write($"  block stuck at build {b.BuildProgress:P0}, integrity {b.EffectiveIntegrity:P0}");
                }
                catch (Exception ex) { if (partial == 1) Log.Write($"Complete block failed: {ex.Message}"); }
            }, includeSubgrids: false);
        }
        Log.Write($"Live build state: {partial} of {blocks} block(s) were unfinished (lowest {min:P0}); completed {fixedUp}.");
    }

    /// <summary>
    /// Is any player within PlayerHoldDistance of the trader? Checks characters (on foot) and each
    /// player's last controlled entity (a cockpit/ship they are flying), ignoring the trader itself.
    /// </summary>
    private static bool IsPlayerNear(Session server)
    {
        double range = TraderConfig.Current.PlayerHoldDistance;
        if (range <= 0 || _ship == null)
            return false;
        Vector3D shipPos;
        try { shipPos = _ship.Data.GetWorldTransform().Position; }
        catch { return false; }
        return NearestPlayerDistance(server, shipPos) <= range;
    }

    // ---------------------------------------------------------------- obstacles

    private static string _shipName = "";
    private static double _lastObstacleScan;
    private static Entity? _baseEntity;

    /// <summary>World bounding sphere of a grid from its BoundingBoxData (grid-local metres).</summary>
    private static bool TryGridSphere(Entity gridEntity, out Vector3D centre, out double radius)
    {
        centre = default; radius = 0;
        try
        {
            if (!gridEntity.Data.TryGet<BoundingBoxData>(out var bb))
                return false;
            var box = bb.BoundingBox;
            var size = box.Max - box.Min;
            if (size.X <= 0 && size.Y <= 0 && size.Z <= 0)
                return false;
            var wt = gridEntity.Data.GetWorldTransform();
            var localCentre = (box.Min + box.Max) * 0.5f;
            centre = wt.Position + ToD(Vector3.Transform(localCentre, wt.Orientation));
            radius = ToD(size).Length() * 0.5;
            return true;
        }
        catch { return false; }
    }

    /// <summary>World bounding sphere of an asteroid (non-planet voxel body).</summary>
    private static bool TryAsteroidSphere(Entity e, out Vector3D centre, out double radius)
    {
        centre = default; radius = 0;
        try
        {
            VoxelStorageComponentBase? vs = null;
            foreach (var c in e.Components)
                if (c is VoxelStorageComponentBase s) { vs = s; break; }
            if (vs == null || vs is VoxelPlanetComponent)
                return false;
            var size = vs.Storage.Size;
            double vsz = vs.VoxelSize;
            var half = new Vector3((float)(size.X * vsz * 0.5), (float)(size.Y * vsz * 0.5), (float)(size.Z * vsz * 0.5));
            // The centred transform's origin is the storage's min corner.
            var wt = vs.ComputeCenteredTransform();
            centre = wt.Position + ToD(Vector3.Transform(half, wt.Orientation));
            radius = ToD(half).Length();
            return true;
        }
        catch { return false; }
    }

    /// <summary>Asteroids and other grids within <paramref name="range"/> of <paramref name="near"/>, as spheres.</summary>
    private static List<(Vector3D, double)> GatherObstacles(Session server, Vector3D near, double range)
    {
        var list = new List<(Vector3D, double)>();
        try
        {
            foreach (var e in server.GetEntitiesOfType<VoxelPhysicsComponent>())
                if (TryAsteroidSphere(e, out var c, out var r) && TraderBrain.Len(c - near) - r < range)
                    list.Add((c, r));
        }
        catch (Exception ex) { LogOnce("asteroids", $"Asteroid scan failed: {ex.Message}"); }
        try
        {
            foreach (var e in server.GetEntitiesOfType<CubeGridComponent>())
            {
                if (_shipGrids.Contains(e) || !ReferenceEquals(e.GetTopLevelParent(), e))
                    continue;
                if (TryGridSphere(e, out var c, out var r) && r > 2 && TraderBrain.Len(c - near) - r < range)
                    list.Add((c, r));
            }
        }
        catch (Exception ex) { LogOnce("grids", $"Grid obstacle scan failed: {ex.Message}"); }
        return list;
    }

    /// <summary>Every ~2 s while the trader flies: refresh obstacles around it and its own size.</summary>
    private static void RefreshObstacles(Session server)
    {
        if (Brain.Now - _lastObstacleScan < 2 || _ship == null)
            return;
        _lastObstacleScan = Brain.Now;
        Vector3D pos;
        try { pos = _ship.Data.GetWorldTransform().Position; }
        catch { return; }

        // Own size: a sphere around the root covering every trader grid.
        double shipR = 0;
        foreach (var g in _shipGrids)
            if (TryGridSphere(g, out var c, out var r))
                shipR = Math.Max(shipR, TraderBrain.Len(c - pos) + r);
        if (shipR > 5)
            Brain.ShipRadius = shipR;

        double range = Math.Max(500, TraderConfig.Current.CruiseSpeed * TraderConfig.Current.AvoidLookAheadSeconds * 2 + Brain.ShipRadius);
        var obstacles = GatherObstacles(server, pos, range);
        if (obstacles.Count != Brain.Obstacles.Count)
            Log.Write($"Obstacles near trader: {obstacles.Count} (ship radius {Brain.ShipRadius:0} m).");
        Brain.Obstacles = obstacles;
    }

    /// <summary>"near Verdure", "in orbit of Kemik", "in deep space, 120 km from Verdure" - for the remote-visit notice.</summary>
    private static string DescribePlace(Session server, Vector3D pos)
    {
        try
        {
            PlanetTrackerSessionComponent? tracker = null;
            try { tracker = server.Get<PlanetTrackerSessionComponent>(); } catch { }
            if (tracker == null && Sessions.Client != null)
                try { tracker = Sessions.Client.Get<PlanetTrackerSessionComponent>(); } catch { }
            if (tracker == null)
            {
                LogOnce("planets", "Planet tracker not found; remote notices won't name a planet.");
                return "";
            }

            string bestName = "";
            double bestAlt = double.MaxValue, bestRadius = 0;
            foreach (var p in tracker.Planets)
            {
                double radius = p.Component.Radius;
                double alt = TraderBrain.Len(pos - p.Transform.Position) - radius;
                if (alt < bestAlt)
                {
                    bestAlt = alt;
                    bestRadius = radius;
                    bestName = Pretty(p.Component.Name);
                }
            }
            if (bestName.Length == 0)
                return "";
            Log.Write($"Nearest planet: {bestName}, altitude {bestAlt / 1000:0.0} km (radius {bestRadius / 1000:0.0} km).");
            if (bestAlt < 0.25 * bestRadius) return $"near {bestName}";
            if (bestAlt < 1.5 * bestRadius) return $"in orbit of {bestName}";
            return $"in deep space, {bestAlt / 1000:0} km from {bestName}";
        }
        catch (Exception ex)
        {
            LogOnce("planets-err", $"Planet lookup failed: {ex.Message}");
            return "";
        }

        // "Planet_Verdure" / "kemik" -> "Verdure" / "Kemik"
        static string Pretty(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Replace('_', ' ').Trim();
            if (s.StartsWith("Planet ", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7).Trim();
            return s.Length == 0 ? raw : char.ToUpperInvariant(s[0]) + s.Substring(1);
        }
    }

    private static double _lastEarshotCheck;

    /// <summary>~1 Hz: is any player within FarVisitDistance of the ship? A player arriving at a remote visit gets greeted.</summary>
    private static void UpdateEarshot(Session server)
    {
        if (Brain.Now - _lastEarshotCheck < 1)
            return;
        _lastEarshotCheck = Brain.Now;
        Vector3D shipPos;
        try { shipPos = _ship!.Data.GetWorldTransform().Position; }
        catch { return; }
        bool remote = NearestPlayerDistance(server, shipPos) > TraderConfig.Current.FarVisitDistance;
        if (remote == _remote)
            return;
        _remote = remote;
        Log.Write(remote ? "Trader is out of earshot of all players." : "A player is within earshot of the trader.");
        if (!remote && Brain.Phase == TraderPhase.Visiting)
        {
            SayLocal(Brain.Pick(TraderConfig.Current.ArrivalLines));
            if (_waresLine.Length > 0) SayLocal(_waresLine);
        }
    }

    /// <summary>
    /// Distance from <paramref name="pos"/> to the nearest player: characters (on foot) and each
    /// player's last controlled entity (cockpit/ship), ignoring the trader's own grids.
    /// double.MaxValue if no player position is known.
    /// </summary>
    private static double NearestPlayerDistance(Session server, Vector3D pos)
    {
        double best = double.MaxValue;

        void Consider(Entity? e)
        {
            if (e == null) return;
            try
            {
                var top = e.GetTopLevelParent();
                if (top == null || top.Scene == null || _shipGrids.Contains(top) || !top.Data.HasTransform())
                    return;
                best = Math.Min(best, TraderBrain.Len(top.Data.GetWorldTransform().Position - pos));
            }
            catch { }
        }

        try
        {
            // NPC characters (e.g. a scavenger boarding crew from the merged HostileScavengers
            // prototype) are not players: they must not make the trader hold or pause its clock.
            IdentitiesSessionComponent? identities = null;
            try { identities = server.Get<IdentitiesSessionComponent>(); } catch { }
            foreach (var c in server.GetEntitiesOfType<CharacterComponent>())
            {
                if (identities != null)
                {
                    try { if (identities.IsNPC(c)) continue; } catch { }
                }
                Consider(c);
            }
        }
        catch (Exception ex) { LogOnce("characters", $"Character scan failed: {ex.Message}"); }

        try
        {
            var perPlayer = server.Get<IPerPlayerData>();
            foreach (var id in perPlayer.GetIdentityIds())
                Consider(perPlayer.GetPerPlayerData<ControlPerPlayerData>(id)?.LastControlledEntity);
        }
        catch (Exception ex) { LogOnce("controlled", $"Controlled-entity scan failed: {ex.Message}"); }
        return best;
    }

    private static readonly HashSet<string> LoggedOnce = new();
    private static void LogOnce(string key, string line) { if (LoggedOnce.Add(key)) Log.Write(line); }

    /// <summary>Per-visit state back to "no visit" (after a despawn or a world change).</summary>
    private static void ResetVisitState()
    {
        _badTicks = 0;
        _stockAt = double.NaN;
        _recheckAt = double.NaN;
        _attacked = false;
        _remote = false;
        _prevPhase = TraderPhase.Idle;
        _waresLine = "";
        _manualSummon = false;
        _baseEntity = null;
        Brain.PlayerNear = false;
        Brain.Obstacles = new();
    }

    private static int _badTicks;

    /// <summary>The ship's current top-level grid and its world transform, or false if none is readable.</summary>
    private static bool TryResolveShip(out Entity ship, out WorldTransform wt)
    {
        ship = null!; wt = default;
        var candidates = new List<Entity>();
        if (_ship != null) candidates.Add(_ship);
        candidates.AddRange(_shipGrids);
        foreach (var e in candidates)
        {
            try
            {
                if (!IsAlive(e))
                    continue;
                var top = e.GetTopLevelParent();
                // Never drive a grid that isn't the trader's own (e.g. a player ship docked to it
                // and re-parented): fall back to the trader grid itself.
                if (top != null && !_shipGrids.Contains(top))
                    top = e;
                if (top == null || top.Scene == null || !top.Data.HasTransform())
                    continue;
                wt = top.Data.GetWorldTransform();
                ship = top;
                if (!ReferenceEquals(top, _ship))
                {
                    Log.Write($"Trader root grid is now \"{top.TryGet<CubeGridComponent>()?.DisplayName}\".");
                    _ship = top;
                }
                return true;
            }
            catch { /* try the next grid */ }
        }
        return false;
    }

    private static Vector3 NoseAxis() => TraderConfig.Current.ForwardAxis.Trim().ToUpperInvariant() switch
    {
        "+Z" or "Z" => Vector3.UnitZ,
        "+X" or "X" => Vector3.UnitX,
        "-X" => -Vector3.UnitX,
        _ => -Vector3.UnitZ,
    };

    private static void Despawn(Session server, string why)
    {
        Log.Write($"Despawning trader ({why}).");
        CloseShipGrids(server);
        _ship = null;
        ResetVisitState();
        Brain.Despawned();
    }

    private static void CloseShipGrids(Session server)
    {
        UnpinGrids();
        int closed = 0;
        foreach (var e in _shipGrids)
        {
            // Never mark an entity twice: a second mark of one already pending close trips a game
            // assert later (crash at exit). Entities pending close have left the scene.
            if (!IsAlive(e) || !Closed.Add(e))
                continue;
            try { server.MarkEntityForClose(e); closed++; }
            catch (Exception ex) { Log.Write($"Close failed: {ex.Message}"); }
        }
        if (_shipGrids.Count > 0)
            Log.Write($"Closed {closed} of {_shipGrids.Count} trader grid(s).");
        _shipGrids = new();
    }

    /// <summary>Entities this plugin has already marked for close (weak, so it never keeps them alive).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Entity, object> ClosedTable = new();
    private static class Closed
    {
        public static bool Add(Entity e) => ClosedTable.TryAdd(e, true);
    }

    // The game's PCU trash removal deletes the smallest NPC grids first when non-player PCU is over
    // its limit - that took the trader's subgrids a few seconds after spawning. Pinning exempts them.
    private static readonly List<IDisposable> Pins = new();

    private static void PinGrids(Session server, HashSet<Entity> grids)
    {
        IGridPinning? pinning = null;
        try { pinning = server.Get<IGridPinning>(); }
        catch (Exception ex) { Log.Write($"Grid pinning unavailable: {ex.Message}"); }
        if (pinning == null)
        {
            Log.Write("Grid pinning service not found; the game's trash removal may delete trader grids.");
            return;
        }
        foreach (var e in grids)
        {
            var grid = e.TryGet<CubeGridComponent>();
            if (grid == null) continue;
            try { Pins.Add(pinning.Pin(grid)); }
            catch (Exception ex) { Log.Write($"Pin failed: {ex.Message}"); }
        }
        Log.Write($"Pinned {Pins.Count} trader grid(s) against trash removal.");
    }

    private static void UnpinGrids()
    {
        foreach (var p in Pins)
        {
            try { p.Dispose(); } catch { }
        }
        Pins.Clear();
    }

    private static bool IsAlive(Entity e)
    {
        try { return e.Scene != null && e.TryGet<CubeGridComponent>() != null; }
        catch { return false; }
    }

    // ---------------------------------------------------------------- damage

    /// <summary>A projectile or explosion hit one of the trader's grids (collisions don't come through here).</summary>
    public static void OnWeaponHit(Entity? grid, string kind)
    {
        if (_ship == null || grid == null || !_shipGrids.Contains(grid))
            return;
        if (!Brain.CanBeAttacked)
            return;
        if (!_attacked)
            Log.Write($"Trader hit by a {kind}.");
        _attacked = true;
    }

    // ---------------------------------------------------------------- trade terminal

    private static List<(ItemDefinition Def, int Price, int Stock, int Kind)>? _pool;

    private static void SetupStock(Session server)
    {
        TraderComponent? trader = null;
        foreach (var g in _shipGrids)
        {
            g.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                foreach (var c in b.Entity.Components)
                    if (c is TraderComponent t) trader ??= t;
            }, includeSubgrids: false);
        }
        if (trader == null)
        {
            Log.Write("No Trade Terminal (TraderComponent) on the trader ship - nothing to sell.");
            TraderClient.Post("(plugin) The trader blueprint has no Trade Terminal block.");
            return;
        }

        var cfg = TraderConfig.Current;
        var pool = _pool ??= BuildPool();
        var picked = new List<(ItemDefinition Def, int Price, int Stock, int Kind)>();
        picked.AddRange(PickKind(pool, 0, cfg.MinOres, cfg.MaxOres));
        picked.AddRange(PickKind(pool, 1, cfg.MinParts, cfg.MaxParts));
        picked.AddRange(PickKind(pool, 2, cfg.MinConsumables, cfg.MaxConsumables));

        var baseStock = new Dictionary<ItemDefinition, TradableItemInfo>();
        foreach (var p in picked)
            baseStock[p.Def] = new TradableItemInfo { Price = p.Price, Stock = p.Stock };
        Hooks.TraderBaseStock!.SetValue(trader, baseStock);

        var inventory = (InventoryComponent)Hooks.TraderInventory!.GetValue(trader)!;
        var names = new List<string>();
        foreach (var p in picked)
        {
            int amount = Math.Max(1, (int)(p.Stock * (0.4 + 0.6 * Rng.NextDouble())));
            inventory.AddItem(new ItemStack(p.Def, amount));
            names.Add(p.Def.DisplayName.EvaluateText());
        }

        int credits = Rng.Next(Math.Min(cfg.MinTraderCredits, cfg.MaxTraderCredits), Math.Max(cfg.MinTraderCredits, cfg.MaxTraderCredits) + 1);
        float current = (float)Hooks.TraderCurrentCredits!.GetValue(trader)!;
        Hooks.TraderModifyCredits!.Invoke(trader, new object[] { credits - current });

        _waresLine = $"Today's wares: {string.Join(", ", names)}. Wallet: {credits:N0} credits for your goods.";
        Log.Write($"Stocked {picked.Count} items ({string.Join(", ", names)}), credits {credits}. Pool size {pool.Count}.");
    }

    /// <summary>Everything any trading station sells, plus the economy's default price list. Kind: 0 ore, 1 parts, 2 consumables.</summary>
    private static List<(ItemDefinition, int, int, int)> BuildPool()
    {
        var cfg = TraderConfig.Current;
        var map = new Dictionary<ItemDefinition, (int Price, int Stock)>();
        var dm = Singleton<DefinitionManager>.Instance;
        foreach (var inv in dm.GetDefinitionsOfTypeAndDescendants<TradingStationInventoryDefinition>())
        {
            foreach (var kv in inv.Items)
            {
                map.TryGetValue(kv.Key, out var old);
                map[kv.Key] = (kv.Value.Price > 0 ? kv.Value.Price : old.Price, Math.Max(old.Stock, kv.Value.Stock));
            }
        }
        var econ = dm.GetConfiguration<EconomyConfiguration>();
        foreach (var kv in econ.DefaultItemPrices)
        {
            if (!map.ContainsKey(kv.Key))
                map[kv.Key] = ((int)Math.Ceiling(kv.Value), cfg.DefaultStock);
        }

        var pool = new List<(ItemDefinition, int, int, int)>();
        foreach (var (def, v) in map)
        {
            var t = def.Type;
            if (v.Price <= 0 || t.HasFlag(ItemTypes.Quest) || t.HasFlag(ItemTypes.Datapad) || t.HasFlag(ItemTypes.BlockSchematic))
                continue;
            int kind = t.HasFlag(ItemTypes.Ore) ? 0
                     : (t.HasFlag(ItemTypes.Component) || t.HasFlag(ItemTypes.Material)) ? 1
                     : (t.HasFlag(ItemTypes.Consumable) || t.HasFlag(ItemTypes.Item)) ? 2 : -1;
            if (kind >= 0)
                pool.Add((def, v.Price, Math.Max(1, v.Stock > 0 ? v.Stock : cfg.DefaultStock), kind));
        }
        Log.Write($"Trade pool: {pool.Count(p => p.Item4 == 0)} ores, {pool.Count(p => p.Item4 == 1)} parts, {pool.Count(p => p.Item4 == 2)} consumables.");
        return pool;
    }

    private static IEnumerable<(ItemDefinition, int, int, int)> PickKind(List<(ItemDefinition Def, int Price, int Stock, int Kind)> pool, int kind, int min, int max)
    {
        var all = pool.Where(p => p.Kind == kind).OrderBy(_ => Rng.Next()).ToList();
        int n = Math.Min(all.Count, Rng.Next(Math.Min(min, max), Math.Max(min, max) + 1));
        return all.Take(n);
    }

    // ---------------------------------------------------------------- housekeeping

    /// <summary>A trader saved with the world would be orphaned on load: remove NPC-owned grids named like the blueprint.</summary>
    private static void RemoveLeftovers(Session server)
    {
        var npc = (IdentityId)Hooks.NpcIdentityProp!.GetValue(null)!;
        var names = TraderConfig.Current.AllBlueprintNames();
        var doomed = new List<Entity>();
        foreach (var gridEntity in server.GetEntitiesOfType<CubeGridComponent>())
        {
            var grid = gridEntity.TryGet<CubeGridComponent>();
            if (grid == null || _shipGrids.Contains(gridEntity) || !names.Contains(grid.DisplayName.ToString()))
                continue;
            if (OwnerOf(gridEntity).Equals(npc))
                doomed.AddRange(grid.GetAllGridsInShip());
        }
        foreach (var e in doomed.Distinct())
        {
            if (!IsAlive(e) || !Closed.Add(e))
                continue;
            try { server.MarkEntityForClose(e); }
            catch (Exception ex) { Log.Write($"Close failed: {ex.Message}"); }
        }
        if (doomed.Count > 0)
            Log.Write($"Removed {doomed.Count} leftover trader grid(s) from a previous session.");
    }

    private static IdentityId OwnerOf(Entity e) => e.GetTopLevelParent().TryGet<OwnershipComponent>()?.Owner ?? default;

    private static Vector3D ToD(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToF(Vector3D v) => new((float)v.X, (float)v.Y, (float)v.Z);
}
