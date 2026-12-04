using System.Diagnostics;
using Keen.Game2.Simulation.GameSystems.Antennas;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Encounters;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.GameSystems.TrashRemoval;
using Keen.Game2.Simulation.Utils;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Extensions;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Game.Utils;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.DCS.Serialization;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils.Cloning;
using Keen.VRage.Physics.Data;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Storage;
using SE2Core;

namespace SE2HostileScavengers.Game;

/// <summary>
/// Server-side raid driver, run from the server scene's Tick prefix (single player: the in-process
/// server thread). Picks the player's base, builds and spawns the ship 10 km out owned by the hostile
/// NPC identity, flies it in, puts the crew out, watches crew losses and ship damage, recalls and leaves.
/// </summary>
internal static class ScavServer
{
    private static readonly RaidBrain Brain = new() { Say = ScavClient.Post, Trace = Log.Write };
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Random Rng = new();

    private static Session? _session;
    private static Entity? _ship;
    private static volatile HashSet<Entity> _shipGrids = new();
    private static HashSet<Entity> _baseGrids = new();
    private static Entity? _baseEntity;
    private static double _lastTick, _lastLogic, _lastObstacleScan, _completeAt = double.NaN, _pilotAt = double.NaN;
    private static bool _manualSummon, _firstTickLogged;
    private static int _badTicks;
    private static string _shipName = "";
    private static Vector3D _spawnPos, _baseUp;
    /// <summary>Decided when the raid starts: crew size, riflemen among them, and the ship's HUD name ("Elite Scavengers KX-47").</summary>
    private static int _crewCount, _riflemen, _blocksEach;
    private static string _shipLabel = "";
    private static double _integrityBaseline;
    private static double _damage, _lastRawDamage;
    private static volatile bool _weaponHitPending;
    private static double _lastWeaponHit = double.NegativeInfinity, _lastApproachLog;
    private static int _templateCursor;

    public static void Tick(Session server) => Hooks.Raids.Run(() => TickImpl(server));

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
            _noseLocal = _roofLocal = null;
            Pins.Clear();
            _pendingClose.Clear(); _pendingPins.Clear(); _pendingCloseAt = double.NaN; // old world: nothing to close
            CrewServer.Forget();
            ShipFactory.Reset();
            _encounterHost = null; _encounterSpawner = null; Hooks.SpawningShip = false;
            _baseGrids = new(); _baseEntity = null; _badTicks = 0;
            _completeAt = _pilotAt = double.NaN; _integrityBaseline = 0; _damage = 0;
            if (Brain.Phase != RaidPhase.Idle) Brain.Abort("world changed");
            Brain.ResetSchedule();
            Interlocked.Exchange(ref ScavClient.SummonRequests, 0);
            Interlocked.Exchange(ref ScavClient.DismissRequests, 0);
            Log.Write($"World loaded. First automatic raid in {ScavengerConfig.Current.FirstRaidMinutes:0} min (Numpad1 summons one now).");
        }

        if (Interlocked.Exchange(ref ScavClient.SummonRequests, 0) > 0)
        {
            if (!ScavengerConfig.Current.Enabled) ScavClient.Post("Hostile Scavengers is disabled in HostileScavengers.json.");
            else if (Brain.Phase == RaidPhase.Idle) { _manualSummon = true; Brain.SummonNow(); Log.Write("Summon key."); }
            else ScavClient.Post("A raid is already under way.");
        }
        if (Interlocked.Exchange(ref ScavClient.DismissRequests, 0) > 0)
        {
            Log.Write("Dismiss key.");
            if (Brain.Phase == RaidPhase.Spawning) { ShipFactory.Reset(); CloseShipGrids(server); Brain.Abort("dismissed while spawning"); }
            else Brain.Dismiss();
        }

        // Every tick: fly the ship, move the crew.
        if (_ship != null && Brain.Phase is not RaidPhase.Idle and not RaidPhase.Spawning)
            Drive(server);
        if (Brain.Phase == RaidPhase.Raiding)
            Hooks.Crew.Run(() => CrewServer.TickRaid(server, now, dt, ShipPos()));
        if (Brain.Phase == RaidPhase.Recalling)
        {
            bool timeUp = now - Brain.PhaseStart > ScavengerConfig.Current.RecallSeconds || Brain.Outcome == RaidOutcome.Dismissed;
            bool done = true;
            Hooks.Crew.Run(() => done = CrewServer.TickRecall(server, ShipPos(), dt, timeUp));
            if (done || timeUp)
            {
                if (_ship != null && ShipPos() is { } sp) Brain.StartLeaving(sp);
                else Despawn(server, "ship gone after recall");
            }
        }

        if (!double.IsNaN(_pendingCloseAt))
        {
            // Pilot out of its seat and removed first; then (at least 1 s later) the ship closes.
            int step = 1;
            Hooks.Pilot.Run(() => step = CrewServer.PilotStep(server, now));
            if (step == 1)
            {
                if (double.IsNaN(_pilotGoneAt)) _pilotGoneAt = now;
                if (now >= _pendingCloseAt && now - _pilotGoneAt >= 1) ClosePending(server);
            }
            else if (step == 2)
            {
                Log.Write("Pilot is still seated after 10 s; leaving the old ship where it is rather than risk a crash.");
                _pendingClose.Clear();
                _pendingPins.Clear();
                _pendingCloseAt = _pilotGoneAt = double.NaN;
            }
        }

        if (now - _lastLogic < 0.25)
            return;
        _lastLogic = now;

        // Safety caps so a stuck phase can never block raids until the world reloads.
        if (Brain.Phase == RaidPhase.Spawning && now - Brain.PhaseStart > 300)
        {
            ShipFactory.Reset();
            CloseShipGrids(server);
            Brain.Abort("ship build took over 5 minutes");
        }
        // Safety cap scaled to how far it has to go (30 km at cruise speed is ~6 min), plus a margin.
        var lc = ScavengerConfig.Current;
        double leaveCap = 120 + Brain.LeaveDistance / Math.Max(10, Math.Min(lc.CruiseSpeed, lc.FleeSpeed)) * 1.5;
        if (Brain.Phase == RaidPhase.Leaving && now - Brain.PhaseStart > leaveCap)
            Despawn(server, $"leaving took over {leaveCap / 60:0} minutes");

        if (_weaponHitPending) { _weaponHitPending = false; _lastWeaponHit = now; }
        if (Brain.Phase == RaidPhase.Approaching && now - _lastApproachLog > 30)
        {
            _lastApproachLog = now;
            Log.Write($"Approaching: {ApproachInfo()}");
        }

        if (Brain.Phase == RaidPhase.Spawning && _encounterSpawner != null)
            PollEncounter(server);

        // Spawning: wait for the ship factory.
        if (Brain.Phase == RaidPhase.Spawning && !ShipFactory.Busy && ShipFactory.TryTake(out var name, out var bundle, out var error))
        {
            if (bundle == null) TryNextTemplate(server, error ?? "no bundle");
            else SpawnShip(server, name, bundle);
        }

        if (_ship != null && !IsAlive(_ship) && !_shipGrids.Any(IsAlive))
        {
            Log.Write("Scavenger ship is gone (destroyed, ground down or removed).");
            _ship = null;
            if (Brain.Phase is RaidPhase.Approaching or RaidPhase.Raiding)
                Brain.UpdateRaid(CrewServer.Total, CrewServer.DeadCount, 1, shipGone: true);
            else if (Brain.Phase == RaidPhase.Leaving)
                Despawn(server, "ship gone");
        }

        if (_ship != null)
        {
            RefreshObstacles(server);
            Hooks.Marker.Run(() => PaintMarkers(server));
            if (!double.IsNaN(_completeAt) && now >= _completeAt)
            {
                _completeAt = double.NaN;
                CompleteBlocks();
                if (ScavengerConfig.Current.DisarmShip)
                    DisarmShip();
                _integrityBaseline = ShipIntegrity();
                Log.Write($"Ship integrity baseline {_integrityBaseline:0.0}.");
            }
            if (!double.IsNaN(_pilotAt) && now >= _pilotAt)
            {
                _pilotAt = double.NaN;
                if (ScavengerConfig.Current.SeatPilot)
                    Hooks.Pilot.Run(() => CrewServer.SeatPilot(server, _shipGrids));
            }
            if (_integrityBaseline > 0)
            {
                // Only integrity lost while weapons are hitting the ship counts; collisions and
                // scrapes are written off (the baseline follows them down).
                double raw = Math.Clamp(1 - ShipIntegrity() / _integrityBaseline, 0, 1);
                double delta = raw - _lastRawDamage;
                _lastRawDamage = raw;
                if (delta > 0.0005)
                {
                    if (Brain.Now - _lastWeaponHit < 3)
                    {
                        double before = _damage;
                        _damage = Math.Min(1, _damage + delta);
                        if (Math.Floor(_damage * 20) > Math.Floor(before * 20)) Log.Write($"Ship damage from weapons {_damage:P0}.");
                    }
                    else if (delta > 0.01)
                        Log.Write($"Ship lost {delta:P0} integrity with no weapon hit (collision?) - not counted. {ApproachInfo()}");
                }
            }
        }

        if (Brain.Phase is RaidPhase.Approaching or RaidPhase.Raiding)
            Brain.UpdateRaid(CrewServer.Total, CrewServer.DeadCount, _damage, shipGone: false);
        if (Brain.Phase == RaidPhase.Raiding && CrewServer.GrindersDone(out string doneWhy))
            Brain.EndHaul(doneWhy);

        if (Brain.Phase == RaidPhase.Approaching && ShipPos() is { } pos && Brain.ReadyToDeploy(pos))
            Deploy(server, pos);

        // A new raid waits until the old ship and its pilot are cleaned up (a few seconds).
        if (Brain.Clock(now) && _ship == null && Brain.Phase == RaidPhase.Idle && double.IsNaN(_pendingCloseAt))
            StartRaid(server);
    }

    // ---------------------------------------------------------------- start

    private static List<string> _templateOrder = new();
    private static WorldTransform _anchor;

    private static void StartRaid(Session server)
    {
        if (!FindBase(server, out var basePos, out var up, out string baseName))
        {
            if (_manualSummon) ScavClient.Post("No player base found - you need a grid you own.");
            _manualSummon = false;
            Brain.Abort("no player-owned grid");
            return;
        }
        _manualSummon = false;
        _baseUp = up;
        // One sphere around ALL the base's grids: they used to count as separate obstacles, each with
        // the ship's size plus a margin around it, which held the ship ~300 m out.
        Brain.BaseRadius = 30;
        if (_baseEntity != null && TryGridSphere(_baseEntity, out var bc, out var br))
        {
            basePos = bc;
            double r = br;
            foreach (var g in _baseGrids)
                if (TryGridSphere(g, out var gc, out var gr)) r = Math.Max(r, RaidBrain.Len(gc - bc) + gr);
            Brain.BaseRadius = r;
        }
        Brain.Obstacles = GatherObstacles(server, basePos, ScavengerConfig.Current.SpawnDistance + 1500, includeBase: false);
        Brain.Obstacles.Add((basePos, Brain.BaseRadius)); // Brain.BaseCentre is set only in BeginRaid
        _lastObstacleScan = Brain.Now;
        _spawnPos = Brain.BeginRaid(basePos, up);
        PickCrew();
        var facing = basePos - _spawnPos;
        var flat = facing - up * RaidBrain.Dot(facing, up);
        _anchor = new WorldTransform(_spawnPos, Quaternion.CreateFromForwardUp(ToF(RaidBrain.Norm(flat)), ToF(up)));
        Log.Write($"Raid on \"{baseName}\" at {basePos} (radius {Brain.BaseRadius:0} m, {_baseGrids.Count} grid(s)); spawning {RaidBrain.Len(_spawnPos - basePos):0} m out. Obstacles: {Brain.Obstacles.Count}.");

        var templates = (ScavengerConfig.Current.ShipTemplates ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        _templateOrder = templates.OrderBy(_ => Rng.Next()).ToList();
        _templateCursor = 0;
        TryNextTemplate(server, null);
    }

    private static void TryNextTemplate(Session server, string? lastError)
    {
        if (lastError != null) Log.Write($"Ship template failed: {lastError}");
        while (_templateCursor < _templateOrder.Count)
        {
            var t = _templateOrder[_templateCursor++];
            if (ShipFactory.Request(server, t, _anchor, out var why))
                return;
            Log.Write($"Ship template \"{t}\" skipped: {why}");
        }
        ScavClient.Post("No scavenger ship template could be built - see the plugin log.");
        Brain.Abort("no usable ship template");
    }

    private static void SpawnShip(Session server, string name, EntityBundle source)
    {
        _shipName = name;
        try { _ship = Spawn(server, source, _spawnPos, Brain.BaseCentre - _spawnPos, _baseUp); }
        catch (Exception ex)
        {
            Log.Write($"Spawn failed: {ex}");
            _ship = null;
            CloseShipGrids(server);
        }
        if (_ship == null)
        {
            if (_encounterSpawner != null) return; // grids arrive shortly; PollEncounter adopts them
            TryNextTemplate(server, "spawn failed");
            return;
        }
        StartFlight();
    }

    private static void StartFlight()
    {
        _damage = 0;
        _lastRawDamage = 0;
        _integrityBaseline = 0;
        _completeAt = Brain.Now + 3;
        _pilotAt = Brain.Now + 4;
        Brain.Spawned();
    }

    /// <summary>The player's base: the biggest grid a player owns, plus player grids touching it.</summary>
    private static bool FindBase(Session server, out Vector3D pos, out Vector3D up, out string name)
    {
        pos = default; up = default; name = "";
        var identities = server.Get<IdentitiesSessionComponent>();
        CubeGridComponent? best = null;
        int bestBlocks = 0;
        var owned = new List<Entity>();
        foreach (var gridEntity in server.GetEntitiesOfType<CubeGridComponent>())
        {
            var grid = gridEntity.TryGet<CubeGridComponent>();
            if (grid == null || _shipGrids.Contains(gridEntity) || !ReferenceEquals(gridEntity.GetTopLevelParent(), gridEntity))
                continue;
            var owner = OwnerOf(gridEntity);
            if (!(identities.IsPlayerIdentity(owner) || (owner.IsValid() && !identities.IsNPC(owner))))
                continue;
            owned.Add(gridEntity);
            int blocks = 0;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(_ => blocks++, includeSubgrids: true);
            if (blocks > bestBlocks) { bestBlocks = blocks; best = grid; }
        }
        if (best == null) return false;

        _baseEntity = best.Entity;
        var wt = best.Entity.Data.GetWorldTransform();
        pos = wt.Position;
        name = best.DisplayName.ToString();
        TryGridSphere(best.Entity, out var centre, out var radius);
        _baseGrids = new HashSet<Entity>(best.GetAllGridsInShip());
        foreach (var e in owned)
            if (TryGridSphere(e, out var c, out var r) && RaidBrain.Len(c - centre) - r < radius + 50)
                foreach (var g in e.TryGet<CubeGridComponent>()!.GetAllGridsInShip()) _baseGrids.Add(g);

        Vector3D g0 = default;
        if (best.Entity.Data.TryGet<GravityEffectData>(out var grav)) g0 = ToD(grav.GravitySum);
        up = RaidBrain.Len(g0) > 0.5 ? RaidBrain.Norm(g0 * -1) : RaidBrain.Norm(ToD(Vector3.Transform(Vector3.UnitY, wt.Orientation)));
        Log.Write($"Base: \"{name}\" ({bestBlocks} blocks), {owned.Count} player grid(s) in world.");
        return true;
    }

    private static Entity? Spawn(Session server, EntityBundle source, Vector3D pos, Vector3D facing, Vector3D up)
    {
        var ctx = new CloningContext(new EntityCloningContext());
        var bundle = source.DeepClone(ref ctx);
        var root = bundle.RootBuilders[0];
        bundle.TransformInvBundle(root.OB<WorldTransformComponent, WorldTransformComponentObjectBuilder>().Transform);
        var flat = facing - up * RaidBrain.Dot(facing, up);
        var rot = Quaternion.CreateFromForwardUp(ToF(RaidBrain.Norm(flat)), ToF(up));
        bundle.TransformBundle(new WorldTransform(pos, rot));
        // Not every root is a plain grid: the game's generated cargo ships carry roots whose physics
        // component isn't GridPhysicsComponent (OB<> throws KeyNotFoundException for those). Skip them;
        // the plugin writes the ship's velocity every tick anyway.
        int roots = 0, reset = 0;
        foreach (var r in bundle.RootBuilders)
        {
            roots++;
            try
            {
                ref var phys = ref r.OB<GridPhysicsComponent, GridPhysicsObjectBuilder>();
                phys.LinearVelocity = default;
                phys.AngularVelocity = default;
                phys.MotionType = BodyArgs.Motion.Dynamic;
                reset++;
            }
            catch (KeyNotFoundException) { }
        }
        Log.Write($"Bundle \"{_shipName}\": {roots} root(s), {reset} with grid physics, {bundle.Builders.Count} entities.");
        foreach (var eob in bundle.Builders)
        {
            var cb = eob.TryGetOB<CubeBlockComponent, CubeBlockObjectBuilder>();
            if (cb == null) continue;
            cb.BuildProgress = 1f;
            cb.HealthIntegrity = 1f;
        }

        var hostile = (IdentityId)Hooks.HostileIdentityProp!.GetValue(null)!;
        server.Get<IGameMode>().PrepareForSpawn(hostile, ref bundle);
        if (bundle == null) throw new InvalidOperationException("PrepareForSpawn returned no bundle");
        Entity[] entities;
        Hooks.BlocksForcedComplete = Hooks.SurvivalResetsSkipped = 0;
        Hooks.SpawningShip = true;
        try { entities = server.Get<IEntitySpawner>().SpawnBundle(bundle); }
        finally { Hooks.SpawningShip = false; }

        var grids = new HashSet<Entity>();
        Entity? rootGrid = null;
        foreach (var e in entities)
        {
            if (e.TryGet<CubeGridComponent>() == null) continue;
            rootGrid ??= e;
            grids.Add(e);
        }
        if (rootGrid == null)
        {
            // The game's cargo ships arrive as one placeholder entity whose EncounterSpawnerComponent
            // then spawns the real grids (from a bundled world save). Keep it and adopt its grids later.
            foreach (var e in entities)
                foreach (var c in e.Components)
                    if (c is EncounterSpawnerComponent sp && _encounterSpawner == null) { _encounterHost = e; _encounterSpawner = sp; }
            if (_encounterSpawner != null)
            {
                _encounterDeadline = Brain.Now + 30;
                bool auto = _encounterSpawner.Automatic;
                // The placeholder creates the real grids a moment later: keep the "born complete"
                // window open until they appear (PollEncounter closes it).
                Hooks.SpawningShip = true;
                if (!auto) _encounterSpawner.Spawn();
                Log.Write($"Spawned encounter placeholder for \"{_shipName}\" (automatic {auto}); waiting for its grids.");
                return null;
            }
            Log.Write($"Spawn of \"{_shipName}\" produced no grid; removing {entities.Length} entities.");
            foreach (var e in entities)
                try { if (e.Scene != null && ClosedTable.TryAdd(e, true)) server.MarkEntityForClose(e); } catch { }
            return null;
        }
        Log.Write($"Spawned \"{_shipName}\": {entities.Length} entities, {grids.Count} grid(s), owner hostile NPC {hostile}.");
        AdoptGrids(server, grids, transferOwnership: false);
        DetectNose(rootGrid);
        return rootGrid;
    }

    private static Entity? _encounterHost;
    private static EncounterSpawnerComponent? _encounterSpawner;
    private static double _encounterDeadline;

    /// <summary>Make these grids the scavenger ship: remember, pin, keep physics awake (and own them, for encounter grids).</summary>
    private static void AdoptGrids(Session server, HashSet<Entity> grids, bool transferOwnership)
    {
        _shipGrids = grids;
        if (transferOwnership)
        {
            var ownership = server.SessionComponents.Components.OfType<OwnershipSessionComponent>().FirstOrDefault();
            var hostile = (IdentityId)Hooks.HostileIdentityProp!.GetValue(null)!;
            int gridOk = 0, blocksOwned = 0, blocksMoved = 0;
            var before = new HashSet<string>();
            foreach (var g in grids)
            {
                var own = g.TryGet<OwnershipComponent>();
                before.Add($"grid:{(own == null ? "none" : own.Owner.ToString())}");
                try { if (ownership != null && own != null && (long)own.Owner != (long)hostile && ownership.TryTransferOwnership(g, hostile)) gridOk++; }
                catch (Exception ex) { Log.Write($"Grid ownership transfer failed: {ex.Message}"); }
                // Blocks carry their own owner too; the HUD colours by it.
                g.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
                {
                    foreach (var c in b.Entity.Components)
                    {
                        if (c is not OwnershipComponent bo) continue;
                        blocksOwned++;
                        if (before.Count < 6) before.Add($"block:{bo.Owner}");
                        if ((long)bo.Owner == (long)hostile) break;
                        try { if (ownership != null && ownership.TryTransferOwnership(b.Entity, hostile)) blocksMoved++; } catch { }
                        break;
                    }
                }, includeSubgrids: false);
            }
            Log.Write($"Ownership -> hostile {hostile}: grids {gridOk}/{grids.Count}, blocks {blocksMoved}/{blocksOwned} moved. Owners before: {string.Join(", ", before)}{(ownership == null ? " (ownership service NOT found)" : "")}.");
        }
        PinGrids(server, grids);
        foreach (var g in grids)
            foreach (var c in g.Components)
                if (c is GridPhysicsComponent gp) { gp.SetAlwaysActive(true); break; }
        Hooks.Marker.Run(() => RenameShip(grids));
        _markerPainted = 0;
    }

    /// <summary>Spawning phase with an encounter placeholder: adopt its grids once they exist.</summary>
    private static void PollEncounter(Session server)
    {
        if (_encounterSpawner == null) return;
        var grids = new HashSet<Entity>();
        try
        {
            foreach (var e in _encounterSpawner.SpawnedEntities)
                if (e != null && e.Scene != null && e.TryGet<CubeGridComponent>() != null) grids.Add(e);
        }
        catch (Exception ex) { Log.Write($"Encounter poll failed: {ex.Message}"); }
        if (grids.Count == 0)
        {
            if (Brain.Now < _encounterDeadline) return;
            Hooks.SpawningShip = false;
            Log.Write($"Encounter \"{_shipName}\" spawned no grids within 30 s.");
            CloseEncounterHost(server);
            TryNextTemplate(server, "encounter spawned no grids");
            return;
        }
        Hooks.SpawningShip = false;
        Log.Write($"During spawn: {Hooks.BlocksForcedComplete} block(s) created fully built, {Hooks.SurvivalResetsSkipped} survival reset(s) skipped.");
        Entity root = grids.OrderByDescending(BlockCount).First();
        Log.Write($"Encounter \"{_shipName}\" spawned {grids.Count} grid(s); root \"{root.TryGet<CubeGridComponent>()?.DisplayName}\" ({BlockCount(root)} blocks).");
        AdoptGrids(server, grids, transferOwnership: true);
        _ship = root;
        DetectNose(root);
        // The encounter places its grids with the world save's own offset (seen: 22 km out, not 10).
        // Shift every ship grid so the root sits at the intended spawn point.
        try
        {
            var rootPos = root.Data.GetWorldTransform().Position;
            var shift = _spawnPos - rootPos;
            // A single-grid ship is also turned to face the base, upright, so it never sets off sideways.
            Quaternion? facing = null;
            if (grids.Count == 1)
            {
                var toBase = Brain.BaseCentre - _spawnPos;
                var flatTo = toBase - _baseUp * RaidBrain.Dot(toBase, _baseUp);
                if (RaidBrain.Len(flatTo) > 1) facing = FacingOrientation(flatTo, _baseUp);
            }
            foreach (var g in grids)
            {
                var wt = g.Data.GetWorldTransform();
                var moved = new WorldTransform(wt.Position + shift, facing ?? wt.Orientation);
                g.Data.Teleport(in moved);
                if (g.Data.Has<RigidBodyData>())
                {
                    ref var body = ref g.Data.GetWritePtr<RigidBodyData>();
                    body.LinearVelocity = default;
                    body.AngularVelocity = default;
                }
            }
            Log.Write($"Moved the ship {RaidBrain.Len(shift):0} m to the spawn point ({Brain.DistanceToBase(_spawnPos):0} m from the base edge){(facing != null ? ", facing the base" : "")}.");
        }
        catch (Exception ex) { Log.Write($"Moving the ship to the spawn point failed: {ex.Message}"); }
        _encounterSpawner = null; // keep the host entity to close with the ship
        StartFlight();
    }

    /// <summary>Any thread (hit hooks): a weapon hit one of the scavenger grids.</summary>
    public static void OnWeaponHit(Entity? grid)
    {
        if (grid != null && _shipGrids.Contains(grid)) _weaponHitPending = true;
    }

    private static string ApproachInfo()
    {
        if (ShipPos() is not { } p) return "ship position unknown";
        var hold = Brain.HoldPoint(p);
        return $"{Brain.DistanceToBase(p):0} m from base edge, {RaidBrain.Len(hold - p):0} m from hold point, ship radius {Brain.ShipRadius:0} m, base radius {Brain.BaseRadius:0} m";
    }

    private static int _markerPainted;
    private static double _lastMarkerPaint;

    /// <summary>Rename every ship grid (the HUD marker shows the grid name) and stop antennas broadcasting a custom message instead.</summary>
    private static void RenameShip(HashSet<Entity> grids)
    {
        string name = _shipLabel;
        if (name.Length == 0) return;
        int renamed = 0, antennas = 0;
        foreach (var g in grids)
        {
            var grid = g.TryGet<CubeGridComponent>();
            if (grid == null) continue;
            grid.DisplayName = new Keen.VRage.Library.Localization.LocalizableText(name);
            renamed++;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                foreach (var c in b.Entity.Components)
                    if (c is AntennaComponent a)
                    {
                        antennas++;
                        try { a.BroadcastCustomMessage = false; } catch (Exception ex) { Log.Write($"Antenna setting failed: {ex.Message}"); }
                    }
            }, includeSubgrids: false);
        }
        Log.Write($"Renamed {renamed} ship grid(s) to \"{name}\" ({antennas} antenna(s)).");
    }

    /// <summary>~1 Hz: paint the ship's HUD markers (found by the ship's name) in the configured colour.</summary>
    private static void PaintMarkers(Session server)
    {
        if (Brain.Now - _lastMarkerPaint < 1) return;
        _lastMarkerPaint = Brain.Now;
        var cfg = ScavengerConfig.Current;
        string name = _shipLabel;
        if (name.Length == 0 || !TryParseColor(cfg.MarkerColor, out var color)) return;
        var comp = server.SessionComponents.Components.OfType<AntennaMarkersSessionComponent>().FirstOrDefault();
        if (comp == null || Hooks.AntennaMarkersField!.GetValue(comp) is not AntennaMarkersSessionComponent.AntennaMarkers markers) return;
        int painted = 0;
        foreach (var m in markers.ActiveMarkers)
        {
            if (m == null || m.Name != name) continue;
            if (m.Color.R != color.R || m.Color.G != color.G || m.Color.B != color.B) { m.Color = color; painted++; }
        }
        if (painted > 0 && _markerPainted++ < 3)
            Log.Write($"Painted {painted} HUD marker(s) \"{name}\" in {cfg.MarkerColor}.");
    }

    private static bool TryParseColor(string? s, out Keen.VRage.Library.Mathematics.ColorSRGB color)
    {
        color = default;
        var p = (s ?? "").Split(new[] { ',' }, StringSplitOptions.TrimEntries);
        if (p.Length < 3 || !byte.TryParse(p[0], out var r) || !byte.TryParse(p[1], out var g) || !byte.TryParse(p[2], out var b)) return false;
        color = new Keen.VRage.Library.Mathematics.ColorSRGB(r / 255f, g / 255f, b / 255f, 1f);
        return true;
    }

    private static int BlockCount(Entity g)
    {
        int n = 0;
        try { g.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(_ => n++, includeSubgrids: false); } catch { }
        return n;
    }

    private static void CloseEncounterHost(Session server)
    {
        var h = _encounterHost;
        _encounterHost = null;
        _encounterSpawner = null;
        Hooks.SpawningShip = false;
        if (h == null) return;
        try { if (h.Scene != null && ClosedTable.TryAdd(h, true)) server.MarkEntityForClose(h); } catch { }
    }

    // ---------------------------------------------------------------- deploy / leave

    private static void Deploy(Session server, Vector3D shipPos)
    {
        int count = _crewCount > 0 ? _crewCount : Brain.Next(ScavengerConfig.Current.MinCrew, ScavengerConfig.Current.MaxCrew);
        int riflemen = Math.Min(_riflemen, count);
        int spawned = 0, quota = _blocksEach > 0 ? _blocksEach : ScavengerConfig.Current.TierFor(count).BlocksEach;
        CrewServer.Say = line => ScavClient.Post(ScavengerConfig.Current.CrewTitle, line);
        Hooks.Crew.Run(() => spawned = CrewServer.Deploy(server, shipPos, Brain.BaseCentre, _baseUp, Brain.ShipRadius, Brain.BaseRadius, count, riflemen, quota, _baseGrids, _shipGrids));
        Log.Write($"Deploying {spawned} crew {Brain.DistanceToBase(shipPos):0} m from the base.");
        Brain.Deployed();
    }

    /// <summary>Crew size, tier and HUD name for this raid (decided as the ship spawns).</summary>
    private static void PickCrew()
    {
        var cfg = ScavengerConfig.Current;
        _crewCount = Math.Max(1, Brain.Next(cfg.MinCrew, cfg.MaxCrew));
        var tier = cfg.TierFor(_crewCount);
        _riflemen = Math.Clamp(tier.Riflemen, 0, _crewCount);
        _blocksEach = Math.Max(1, tier.BlocksEach);
        string name = string.IsNullOrWhiteSpace(tier.Name) ? (cfg.ShipName?.Trim() ?? "") : tier.Name.Trim();
        if (cfg.ShipId && name.Length > 0)
        {
            const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ";
            name += $" {letters[Rng.Next(letters.Length)]}{letters[Rng.Next(letters.Length)]}-{Rng.Next(10, 100)}";
        }
        _shipLabel = name;
        Log.Write($"Crew this raid: {_crewCount} ({_riflemen} with rifles, {_blocksEach} blocks each); ship broadcasts as \"{_shipLabel}\".");
    }

    private static void Drive(Session server)
    {
        if (!TryResolveShip(out var ship, out var wt))
        {
            if (++_badTicks == 1) Log.Write("Ship transform unreadable; re-resolving.");
            if (_badTicks > 120) Despawn(server, "ship transform lost");
            return;
        }
        _badTicks = 0;
        if (!Brain.Steer(wt.Position, out var vel, out var fwd, out var up))
        {
            Despawn(server, "left the area");
            return;
        }
        var nose = ToD(Vector3.Transform(NoseAxis(), wt.Orientation));
        var roof = ToD(Vector3.Transform(RoofAxis(), wt.Orientation));
        var flat = fwd - up * RaidBrain.Dot(fwd, up);
        Vector3D omega = default;
        if (RaidBrain.Len(flat) > 1e-3) omega += RaidBrain.Cross(nose, RaidBrain.Norm(flat));
        omega += RaidBrain.Cross(roof, up);
        omega = RaidBrain.Clamp(omega * ScavengerConfig.Current.TurnRate, 0.5);
        ref var body = ref ship.Data.GetWritePtr<RigidBodyData>();
        body.LinearVelocity = ToF(vel);
        body.AngularVelocity = ToF(omega);
    }

    private static void Despawn(Session server, string why)
    {
        Log.Write($"Raid over ({why}, outcome {Brain.Outcome}).");
        // Crew and the seated pilot go first; the ship's grids close a couple of seconds later.
        // Closing the ship in the same tick as its seated pilot crashed the game (the seat's
        // "pilot removed" handler ran on a seat that was being torn down - NullReferenceException).
        Hooks.Crew.Run(() => CrewServer.Finish(server));
        Hooks.Pilot.Run(() => CrewServer.ReleasePilot(Brain.Now));
        DeferShipClose(server);
        _ship = null;
        _baseGrids = new();
        _baseEntity = null;
        _completeAt = _pilotAt = double.NaN;
        _integrityBaseline = 0;
        _damage = 0;
        Brain.Obstacles = new();
        Brain.Despawned();
    }

    // ---------------------------------------------------------------- ship state

    private static Vector3D? ShipPos()
    {
        if (_ship == null) return null;
        try { return _ship.Data.GetWorldTransform().Position; }
        catch { return null; }
    }

    /// <summary>Sum of block integrity over the ship (0 for blocks that are gone).</summary>
    private static double ShipIntegrity()
    {
        double sum = 0;
        foreach (var e in _shipGrids)
        {
            try
            {
                if (!IsAlive(e)) continue;
                e.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b => sum += Math.Clamp(b.EffectiveIntegrity, 0, 1), includeSubgrids: false);
            }
            catch { }
        }
        return sum;
    }

    private static void CompleteBlocks()
    {
        int partial = 0;
        foreach (var e in _shipGrids)
        {
            e.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                if (b.EffectiveBuildProgress >= 0.999f) return;
                partial++;
                try { for (int i = 0; i < 4 && b.EffectiveBuildProgress < 0.999f; i++) b.ChangeBuildProgress(1f); }
                catch { }
            }, includeSubgrids: false);
        }
        if (partial > 0) Log.Write($"Completed {partial} unfinished ship block(s).");
    }

    /// <summary>
    /// Removes every weapon block (turrets, guns, launchers) from the ship, subgrids included.
    /// Uses the grinder's path: build progress to 0 makes the game take the block off the grid
    /// (no drops). Called before the integrity baseline, so it never counts as damage.
    /// </summary>
    private static void DisarmShip()
    {
        var weapons = new List<CubeBlockComponent>();
        var kinds = new HashSet<string>();
        foreach (var e in _shipGrids)
        {
            try
            {
                e.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
                {
                    foreach (var comp in b.Entity.All<Component>())
                    {
                        string n = comp.GetType().FullName ?? "";
                        if (n.Contains(".Weapons.") || n.Contains("Turret"))
                        {
                            weapons.Add(b);
                            kinds.Add(comp.GetType().Name);
                            break;
                        }
                    }
                }, includeSubgrids: false);
            }
            catch (Exception ex) { Log.Write($"Disarm scan failed on a grid: {ex.Message}"); }
        }
        int removed = 0;
        foreach (var b in weapons)
        {
            try
            {
                for (int i = 0; i < 4 && b.Entity.Scene != null && b.EffectiveBuildProgress > 0f; i++)
                    b.ChangeBuildProgress(-1f);
                removed++;
            }
            catch (Exception ex) { Log.Write($"Disarm: could not remove a weapon block: {ex.Message}"); }
        }
        Log.Write($"Disarmed ship: removed {removed}/{weapons.Count} weapon block(s) [{string.Join(", ", kinds)}].");
    }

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
                if (!IsAlive(e)) continue;
                var top = e.GetTopLevelParent();
                if (top != null && !_shipGrids.Contains(top)) top = e;
                if (top == null || top.Scene == null || !top.Data.HasTransform()) continue;
                wt = top.Data.GetWorldTransform();
                ship = top;
                _ship = top;
                return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>The ship's nose and roof in grid axes, read from its cockpit/control seat (null = use ForwardAxis / +Y).</summary>
    private static Vector3? _noseLocal, _roofLocal;

    private static Vector3 NoseAxis() => _noseLocal ?? ConfigNoseAxis();
    private static Vector3 RoofAxis() => _roofLocal ?? Vector3.UnitY;

    /// <summary>
    /// Work out which grid axis is the nose: a seated pilot faces forward, so take the cockpit or
    /// control seat's forward and up, bring them into the grid's frame and snap each to the nearest
    /// axis. The game's ships don't all share -Z as their nose (one arrived flying sideways).
    /// </summary>
    private static void DetectNose(Entity root)
    {
        _noseLocal = _roofLocal = null;
        try
        {
            Entity? seatBlock = null;
            string seatName = "";
            root.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                foreach (var c in b.Entity.Components)
                {
                    if (c is not Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable.SeatComponent) continue;
                    string n = "";
                    try { n = b.Definition.UIData.Name.ToString() ?? ""; } catch { }
                    bool control = n.Contains("Cockpit", StringComparison.OrdinalIgnoreCase) || n.Contains("Control", StringComparison.OrdinalIgnoreCase) || n.Contains("Flight", StringComparison.OrdinalIgnoreCase);
                    bool haveControl = seatName.Contains("Cockpit", StringComparison.OrdinalIgnoreCase) || seatName.Contains("Control", StringComparison.OrdinalIgnoreCase) || seatName.Contains("Flight", StringComparison.OrdinalIgnoreCase);
                    if (seatBlock == null || (control && !haveControl)) { seatBlock = b.Entity; seatName = n; }
                }
            }, includeSubgrids: false);
            if (seatBlock == null) { Log.Write($"Ship has no seat; nose from ForwardAxis ({ScavengerConfig.Current.ForwardAxis})."); return; }
            var gridQ = root.Data.GetWorldTransform().Orientation;
            var seatQ = seatBlock.Data.GetWorldTransform().Orientation;
            var inv = Quaternion.Inverse(gridQ);
            var nose = SnapAxis(Vector3.Transform(Vector3.Transform(-Vector3.UnitZ, seatQ), inv));
            var roof = SnapAxis(Vector3.Transform(Vector3.Transform(Vector3.UnitY, seatQ), inv));
            if (Math.Abs(Vector3.Dot(nose, roof)) > 0.5) { Log.Write($"Seat \"{seatName}\" gives no usable nose; using ForwardAxis."); return; }
            _noseLocal = nose;
            _roofLocal = roof;
            Log.Write($"Ship nose from \"{seatName}\": grid {AxisName(nose)} (roof {AxisName(roof)}).");
        }
        catch (Exception ex) { Log.Write($"Nose detection failed ({ex.Message}); using ForwardAxis."); }
    }

    private static Vector3 SnapAxis(Vector3 v)
    {
        float ax = Math.Abs(v.X), ay = Math.Abs(v.Y), az = Math.Abs(v.Z);
        if (ax >= ay && ax >= az) return new Vector3(Math.Sign(v.X), 0, 0);
        if (ay >= az) return new Vector3(0, Math.Sign(v.Y), 0);
        return new Vector3(0, 0, Math.Sign(v.Z));
    }

    private static string AxisName(Vector3 a) => a.X > 0.5f ? "+X" : a.X < -0.5f ? "-X" : a.Y > 0.5f ? "+Y" : a.Y < -0.5f ? "-Y" : a.Z > 0.5f ? "+Z" : "-Z";

    /// <summary>Grid orientation whose nose points along <paramref name="fwd"/> and roof along <paramref name="up"/>.</summary>
    private static Quaternion FacingOrientation(Vector3D fwd, Vector3D up)
    {
        var f = ToF(RaidBrain.Norm(fwd));
        var u = ToF(RaidBrain.Norm(up));
        var nose = NoseAxis();
        var roof = RoofAxis();
        var side = Vector3.Cross(nose, roof);
        var sideW = Vector3.Cross(f, u);
        // A rotation keeps cross products, so nose->f, roof->u, nose x roof -> f x u fixes every axis.
        Vector3 Map(Vector3 local)
        {
            if (Vector3.Dot(local, nose) > 0.5f) return f;
            if (Vector3.Dot(local, nose) < -0.5f) return -f;
            if (Vector3.Dot(local, roof) > 0.5f) return u;
            if (Vector3.Dot(local, roof) < -0.5f) return -u;
            return Vector3.Dot(local, side) > 0 ? sideW : -sideW;
        }
        return Quaternion.CreateFromForwardUp(Map(-Vector3.UnitZ), Map(Vector3.UnitY));
    }

    private static Vector3 ConfigNoseAxis() => ScavengerConfig.Current.ForwardAxis.Trim().ToUpperInvariant() switch
    {
        "+Z" or "Z" => Vector3.UnitZ,
        "+X" or "X" => Vector3.UnitX,
        "-X" => -Vector3.UnitX,
        _ => -Vector3.UnitZ,
    };

    // ---------------------------------------------------------------- obstacles

    private static bool TryGridSphere(Entity gridEntity, out Vector3D centre, out double radius)
    {
        centre = default; radius = 0;
        try
        {
            if (!gridEntity.Data.TryGet<BoundingBoxData>(out var bb)) return false;
            var box = bb.BoundingBox;
            var size = box.Max - box.Min;
            if (size.X <= 0 && size.Y <= 0 && size.Z <= 0) return false;
            var wt = gridEntity.Data.GetWorldTransform();
            centre = wt.Position + ToD(Vector3.Transform((box.Min + box.Max) * 0.5f, wt.Orientation));
            radius = ToD(size).Length() * 0.5;
            return true;
        }
        catch { return false; }
    }

    private static bool TryAsteroidSphere(Entity e, out Vector3D centre, out double radius)
    {
        centre = default; radius = 0;
        try
        {
            VoxelStorageComponentBase? vs = null;
            foreach (var c in e.Components)
                if (c is VoxelStorageComponentBase s) { vs = s; break; }
            if (vs == null || vs is VoxelPlanetComponent) return false;
            var size = vs.Storage.Size;
            double vsz = vs.VoxelSize;
            var half = new Vector3((float)(size.X * vsz * 0.5), (float)(size.Y * vsz * 0.5), (float)(size.Z * vsz * 0.5));
            var wt = vs.ComputeCenteredTransform();
            centre = wt.Position + ToD(Vector3.Transform(half, wt.Orientation));
            radius = ToD(half).Length();
            return true;
        }
        catch { return false; }
    }

    private static List<(Vector3D, double)> GatherObstacles(Session server, Vector3D near, double range, bool includeBase)
    {
        var list = new List<(Vector3D, double)>();
        try
        {
            foreach (var e in server.GetEntitiesOfType<VoxelPhysicsComponent>())
                if (TryAsteroidSphere(e, out var c, out var r) && RaidBrain.Len(c - near) - r < range)
                    list.Add((c, r));
        }
        catch { }
        try
        {
            foreach (var e in server.GetEntitiesOfType<CubeGridComponent>())
            {
                if (_shipGrids.Contains(e) || !ReferenceEquals(e.GetTopLevelParent(), e)) continue;
                if (ReferenceEquals(e, _baseEntity) || _baseGrids.Contains(e)) continue; // covered by the base sphere below
                if (TryGridSphere(e, out var c, out var r) && r > 2 && RaidBrain.Len(c - near) - r < range)
                    list.Add((c, r));
            }
        }
        catch { }
        if (includeBase)
            list.Add((Brain.BaseCentre, Brain.BaseRadius)); // RaidBrain skips this one on final approach
        return list;
    }

    private static void RefreshObstacles(Session server)
    {
        if (Brain.Now - _lastObstacleScan < 2 || ShipPos() is not { } pos) return;
        _lastObstacleScan = Brain.Now;
        double shipR = 0;
        foreach (var g in _shipGrids)
            if (TryGridSphere(g, out var c, out var r))
                shipR = Math.Max(shipR, RaidBrain.Len(c - pos) + r);
        if (shipR > 5) Brain.ShipRadius = shipR;
        double range = Math.Max(800, ScavengerConfig.Current.CruiseSpeed * ScavengerConfig.Current.AvoidLookAheadSeconds * 2 + Brain.ShipRadius);
        Brain.Obstacles = GatherObstacles(server, pos, range, includeBase: true);
    }

    // ---------------------------------------------------------------- housekeeping

    private static void CloseShipGrids(Session server)
    {
        UnpinGrids();
        CloseEncounterHost(server);
        foreach (var e in _shipGrids)
        {
            if (!IsAlive(e) || !ClosedTable.TryAdd(e, true)) continue;
            try { server.MarkEntityForClose(e); }
            catch (Exception ex) { Log.Write($"Close failed: {ex.Message}"); }
        }
        _shipGrids = new();
    }

    private static readonly List<Entity> _pendingClose = new();
    private static readonly List<IDisposable> _pendingPins = new();
    private static double _pendingCloseAt = double.NaN, _pilotGoneAt = double.NaN;

    /// <summary>Hand the ship's grids (and the encounter placeholder) to a close that runs 2 s from now.</summary>
    private static void DeferShipClose(Session server)
    {
        _pendingClose.AddRange(_shipGrids);
        if (_encounterHost != null) _pendingClose.Add(_encounterHost);
        _encounterHost = null;
        _encounterSpawner = null;
        Hooks.SpawningShip = false;
        _pendingPins.AddRange(Pins);
        Pins.Clear();
        _shipGrids = new();
        _pendingCloseAt = Brain.Now + 2;
        _pilotGoneAt = double.NaN;
    }

    private static void ClosePending(Session server)
    {
        _pendingCloseAt = _pilotGoneAt = double.NaN;
        foreach (var p in _pendingPins) { try { p.Dispose(); } catch { } }
        _pendingPins.Clear();
        int closed = 0;
        foreach (var e in _pendingClose)
        {
            try
            {
                if (e.Scene == null || !ClosedTable.TryAdd(e, true)) continue;
                server.MarkEntityForClose(e);
                closed++;
            }
            catch (Exception ex) { Log.Write($"Close failed: {ex.Message}"); }
        }
        _pendingClose.Clear();
        Log.Write($"Closed the old ship ({closed} entit{(closed == 1 ? "y" : "ies")}).");
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Entity, object> ClosedTable = new();
    private static readonly List<IDisposable> Pins = new();

    private static void PinGrids(Session server, HashSet<Entity> grids)
    {
        IGridPinning? pinning = null;
        try { pinning = server.Get<IGridPinning>(); } catch { }
        if (pinning == null) { Log.Write("Grid pinning not found; trash removal may delete the ship."); return; }
        foreach (var e in grids)
        {
            var grid = e.TryGet<CubeGridComponent>();
            if (grid == null) continue;
            try { Pins.Add(pinning.Pin(grid)); } catch { }
        }
    }

    private static void UnpinGrids()
    {
        foreach (var p in Pins) { try { p.Dispose(); } catch { } }
        Pins.Clear();
    }

    private static bool IsAlive(Entity e)
    {
        try { return e.Scene != null && e.TryGet<CubeGridComponent>() != null; }
        catch { return false; }
    }

    private static IdentityId OwnerOf(Entity e) => e.GetTopLevelParent().TryGet<OwnershipComponent>()?.Owner ?? default;

    private static Vector3D ToD(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToF(Vector3D v) => new((float)v.X, (float)v.Y, (float)v.Z);
}
