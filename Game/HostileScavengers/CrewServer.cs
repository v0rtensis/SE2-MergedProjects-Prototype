using Keen.Game2.Simulation.GameSystems.AI.NPC;
using Keen.Game2.Simulation.GameSystems.Economy;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Definitions;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics;
using Keen.VRage.Core.Game.Components;
using Keen.Game2.Simulation.Utils;
using Keen.VRage.Physics.Data;
using Keen.VRage.Physics.Queries;
using Keen.VRage.Physics.Utils;
using Keen.VRage.Core.Game.GameSystems.Queries;
using Keen.VRage.AI.BehaviorTree.Definitions;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using SE2Core;
using ToolComponent = Keen.Game2.Simulation.WorldObjects.Tools.ToolComponent;
using KBuffer = Keen.VRage.Library.Memory.Buffer;
using KTask = Keen.VRage.Library.Threading.Task;
using KTaskExtensions = Keen.VRage.Library.Threading.TaskExtensions;

namespace SE2HostileScavengers.Game;

/// <summary>
/// The boarding crew and the pilot (server). NPCs come from the game's own NPC spawner (hostile,
/// holding a grinder) without a behaviour tree: the game's trees are all combat trees, so this class
/// moves them itself - fly to a base block, grind it with the game's own grind steps (items into the
/// NPC's inventory), pick the next one. A killed NPC drops a backpack with its inventory: the game
/// does that for every character, so the stolen parts and the random loot added at spawn end up in it.
/// </summary>
internal static class CrewServer
{
    private sealed class Member
    {
        public Entity Npc = null!;
        public string Name = "";
        public CubeBlockComponent? Target;
        public double NextGrind, TargetSince, NextLook;
        public bool Dead, Gone;
        /// <summary>Riflemen glide to a post outside the base, then are handed to the game's combat AI (Armed).</summary>
        public bool Rifleman, Armed;
        /// <summary>Grinders: blocks to grind before heading back (tier BlocksEach); Returning = on the way back; Home = made it aboard.</summary>
        public int Quota;
        public bool Returning, Home;
        /// <summary>False when the last sight ray hit a base grid but no block could be read: don't grind through it.</summary>
        public bool CanGrind;
        public int Index;
        public Vector3D? Post;
        /// <summary>Where the grinder hovers to work: just outside the surface the ray found first.</summary>
        public Vector3D? Stand;
        public Vector3D Aim;
        public int Blocked;
        public readonly HashSet<CubeBlockComponent> Skip = new();
        public int BlocksGround;
        public double ItemsTaken;
    }

    private static readonly List<Member> Members = new();
    private static readonly Random Rng = new();
    public static Entity? PilotNpc;
    /// <summary>The seat the pilot was put in (to unseat it properly before removing it).</summary>
    private static SeatComponent? _pilotSeat;
    private static double _releaseStarted = double.NaN, _pilotFreeAt = double.NaN;
    private static List<CubeBlockComponent> _baseBlocks = new();
    private static double _lastBlockScan = double.NegativeInfinity;
    private static HashSet<Entity> _baseGrids = new();
    private static HashSet<Entity> _shipGrids = new();
    private static List<CubeBlockComponent> _baseDoors = new();
    private static Session? _server;
    private static Vector3D _basePos, _shipPos, _up = new(0, 1, 0);
    private static double _baseRadius;
    private static bool _firstMoveLogged, _firstGrindLogged, _firstRayLogged;
    private static readonly HashSet<CubeBlockComponent> _doorsLogged = new();
    private static double _lastFullLine = double.NegativeInfinity;
    /// <summary>Notification sink (set by ScavServer to the raid's Say).</summary>
    public static Action<string> Say = _ => { };

    public static int Total => Members.Count;
    public static int DeadCount => Members.Count(m => m.Dead);
    public static int AliveAboard => Members.Count(m => !m.Dead && !m.Gone);

    // ---------------------------------------------------------------- spawning

    private static NPCSpawnerSessionComponent? Spawner(Session server) =>
        server.SessionComponents.Components.OfType<NPCSpawnerSessionComponent>().FirstOrDefault();

    private static bool TryPrefab(string guid, out PrefabDefinition prefab)
    {
        prefab = null!;
        return Guid.TryParse(guid, out var g)
               && Singleton<DefinitionManager>.Instance.TryGetDefinition(g, out Definition? d)
               && (prefab = (d as PrefabDefinition)!) != null;
    }

    /// <summary>Put the boarding party out beside the ship, on the base side. Returns how many spawned.</summary>
    public static int Deploy(Session server, Vector3D shipPos, Vector3D basePos, Vector3D up, double shipRadius, double baseRadius, int count, int riflemen, int quota, HashSet<Entity> baseGrids, HashSet<Entity> shipGrids)
    {
        _baseGrids = baseGrids;
        _shipGrids = shipGrids;
        _server = server;
        _basePos = basePos;
        _shipPos = shipPos;
        _up = RaidBrain.Norm(up);
        _baseRadius = baseRadius;
        _lastBlockScan = double.NegativeInfinity;
        var spawner = Spawner(server);
        var cfg = ScavengerConfig.Current;
        if (spawner == null) { Log.Write("NPC spawner session component not found; no crew."); return 0; }
        if (!TryPrefab(cfg.NpcPrefabGuid, out var npcPrefab)) { Log.Write($"NPC prefab {cfg.NpcPrefabGuid} not found; no crew."); return 0; }
        string toolGuid = ScavengerConfig.ToolPrefabFor(cfg.GrinderPrefabGuid);
        if (toolGuid != cfg.GrinderPrefabGuid.Trim().ToLowerInvariant())
            Log.Write($"GrinderPrefabGuid {cfg.GrinderPrefabGuid} is a grinder ITEM prefab (no ToolComponent: invisible in hand, crashes on death); using its tool prefab {toolGuid}.");
        PrefabDefinition? grinder = TryPrefab(toolGuid, out var gp) ? gp : null;
        if (grinder == null) Log.Write($"Grinder prefab {cfg.GrinderPrefabGuid} not found; crew comes empty-handed (still grinds).");

        var toBase = RaidBrain.Norm(basePos - shipPos);
        var side = RaidBrain.Norm(RaidBrain.Cross(toBase, up));
        if (RaidBrain.Len(side) < 0.5) side = RaidBrain.Norm(RaidBrain.Cross(toBase, new Vector3D(1, 0, 0)));
        var rot = Quaternion.CreateFromForwardUp(ToF(toBase), ToF(up));
        PrefabDefinition? rifle = riflemen > 0 && TryPrefab(cfg.RiflePrefabGuid, out var rp) ? rp : null;
        if (riflemen > 0 && rifle == null) Log.Write($"Rifle prefab {cfg.RiflePrefabGuid} not found; riflemen come with grinders instead.");

        int spawned = 0, inHand = 0, gunners = 0;
        for (int i = 0; i < count; i++)
        {
            var pos = shipPos + toBase * (shipRadius * 0.7 + 6) + side * ((i - (count - 1) / 2.0) * 2.5) + up * ((i % 2) * 2.0);
            bool isRifleman = i < riflemen && rifle != null;
            string name = isRifleman ? $"Scavenger gunner {i + 1}" : $"Scavenger {i + 1}";
            try
            {
                var npc = spawner.SpawnNPC(npcPrefab, new WorldTransform(pos, rot), true, null, name, isRifleman ? rifle : grinder).Character;
                bool tool = HasWorkingTool(npc);
                if (isRifleman && !tool)
                {
                    // A tool without ToolComponent crashes the game when the NPC dies: never keep one.
                    Log.Write($"{name}: rifle prefab {cfg.RiflePrefabGuid} gave no working tool; sending a grinder instead.");
                    Despawn(server, spawner, npc);
                    isRifleman = false;
                    name = $"Scavenger {i + 1}";
                    npc = spawner.SpawnNPC(npcPrefab, new WorldTransform(pos, rot), true, null, name, grinder).Character;
                    tool = HasWorkingTool(npc);
                }
                var m = new Member { Npc = npc, Name = name, Rifleman = isRifleman, Index = i, Quota = Math.Max(1, quota) };
                Members.Add(m);
                AddRandomLoot(npc);
                if (isRifleman) { AddMagazines(npc); gunners++; }
                spawned++;
                if (tool) inHand++;
            }
            catch (Exception ex) { Log.Write($"Crew spawn {i + 1} failed: {ex.Message}"); }
        }
        Log.Write($"Crew deployed: {spawned}/{count} ({gunners} riflemen), {inHand} holding a working tool; grinders head back after {Math.Max(1, quota)} block(s) each.");
        return spawned;
    }

    // ---------------------------------------------------------------- riflemen

    /// <summary>
    /// Where rifleman number k takes up position: just outside the base on the ship's side, spread
    /// sideways, dropped onto whatever is below (terrain or a grid) so the game's AI starts on its feet.
    /// </summary>
    private static Vector3D PostFor(int k)
    {
        var rel = _shipPos - _basePos;
        var flat = rel - _up * RaidBrain.Dot(rel, _up);
        var dir = RaidBrain.Len(flat) > 1 ? RaidBrain.Norm(flat) : RaidBrain.Norm(rel);
        var side = RaidBrain.Norm(RaidBrain.Cross(dir, _up));
        double spread = (k % 2 == 0 ? 1 : -1) * (4 + 4 * (k / 2));
        var p = _basePos + dir * (_baseRadius + ScavengerConfig.Current.RiflemanPostDistance) + side * spread;
        if (CastFirst(p + _up * 40, p - _up * 120, ignoreShip: true, out var hit))
            return hit.Pos + _up * 1.0;
        return p;
    }

    /// <summary>
    /// Hand a rifleman over to the game's combat AI: the tree is set only at spawn, so spawn an armed
    /// NPC with the tree in the glider's place (same transform, fresh ammo and loot) and remove the glider.
    /// </summary>
    private static void Arm(Member m)
    {
        var cfg = ScavengerConfig.Current;
        var server = _server;
        var spawner = server != null ? Spawner(server) : null;
        m.Armed = true; // tried once either way
        if (spawner == null || !TryPrefab(cfg.NpcPrefabGuid, out var npcPrefab) || !TryPrefab(cfg.RiflePrefabGuid, out var rifle))
        {
            Log.Write($"{m.Name}: cannot hand over to the combat AI (prefabs/spawner missing); it stays put.");
            return;
        }
        BehaviorTreeDefinition? tree = null;
        if (Guid.TryParse(cfg.RiflemanTreeGuid, out var tg) && Singleton<DefinitionManager>.Instance.TryGetDefinition(tg, out Definition? td))
            tree = td as BehaviorTreeDefinition;
        if (tree == null) { Log.Write($"{m.Name}: behaviour tree {cfg.RiflemanTreeGuid} not found; it stays put."); return; }
        try
        {
            var at = m.Npc.Data.GetWorldTransform();
            var face = _basePos - at.Position;
            var flatFace = face - _up * RaidBrain.Dot(face, _up);
            if (RaidBrain.Len(flatFace) < 0.1) flatFace = RaidBrain.Norm(RaidBrain.Cross(_up, new Vector3D(1, 0, 0)));
            var wt = new WorldTransform(at.Position, Quaternion.CreateFromForwardUp(ToF(RaidBrain.Norm(flatFace)), ToF(_up)));
            var armed = spawner.SpawnNPC(npcPrefab, wt, true, tree, m.Name, rifle).Character;
            if (!HasWorkingTool(armed))
            {
                Log.Write($"{m.Name}: the armed replacement has no working rifle; keeping the glider as a grinder.");
                Despawn(server!, spawner, armed);
                m.Rifleman = false;
                return;
            }
            AddRandomLoot(armed);
            AddMagazines(armed);
            Despawn(server!, spawner, m.Npc);
            m.Npc = armed;
            Log.Write($"{m.Name} took position {RaidBrain.Len(wt.Position - _basePos) - _baseRadius:0} m from the base and is now on the game's combat AI.");
        }
        catch (Exception ex) { Log.Write($"{m.Name}: combat AI hand-over failed: {ex.Message}"); }
    }

    private static bool HasWorkingTool(Entity npc)
    {
        try { return npc.TryGet<ToolsComponent>()?.CurrentTool?.TryGet<ToolComponent>() != null; }
        catch { return false; }
    }

    private static void AddMagazines(Entity npc)
    {
        var cfg = ScavengerConfig.Current;
        if (cfg.RifleMagazines <= 0) return;
        var inv = InventoryOf(npc);
        if (inv == null) return;
        if (!Guid.TryParse(cfg.RifleMagazineGuid, out var g) || !Singleton<DefinitionManager>.Instance.TryGetDefinition(g, out Definition? d) || d is not ItemDefinition mag)
        {
            Log.Write($"Rifle magazine item {cfg.RifleMagazineGuid} not found.");
            return;
        }
        try { inv.AddItem(new ItemStack(mag, cfg.RifleMagazines)); }
        catch (Exception ex) { Log.Write($"Adding magazines failed: {ex.Message}"); }
    }

    /// <summary>Spawn the pilot at a seat of the ship and sit it down (async; best effort).</summary>
    public static void SeatPilot(Session server, IEnumerable<Entity> shipGrids)
    {
        var spawner = Spawner(server);
        if (spawner == null || !TryPrefab(ScavengerConfig.Current.NpcPrefabGuid, out var npcPrefab))
            return;
        SeatComponent? seat = null;
        string seatName = "";
        foreach (var g in shipGrids)
        {
            g.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                foreach (var c in b.Entity.Components)
                {
                    if (c is not SeatComponent s) continue;
                    string n = BlockName(b);
                    // Prefer a cockpit/control seat over passenger seats.
                    bool better = seat == null || (n.Contains("Cockpit", StringComparison.OrdinalIgnoreCase) && !seatName.Contains("Cockpit", StringComparison.OrdinalIgnoreCase));
                    if (better) { seat = s; seatName = n; }
                }
            }, includeSubgrids: false);
        }
        if (seat == null) { Log.Write("Ship has no seat; no pilot."); return; }
        try
        {
            var wt = seat.Entity.Data.GetWorldTransform();
            PilotNpc = spawner.SpawnNPC(npcPrefab, wt, true, null, "Scavenger pilot", null).Character;
            if (!seat.CanSeat(PilotNpc))
            {
                Log.Write($"Seat \"{seatName}\" refuses the pilot (CanSeat false: unpowered/occupied/not seatable).");
                return;
            }
            _pilotSeat = seat;
            KTaskExtensions.SkipWait(SitAsync(seat, PilotNpc, seatName));
        }
        catch (Exception ex) { Log.Write($"Pilot spawn failed: {ex.Message}"); }
    }

    private static async KTask SitAsync(SeatComponent seat, Entity pilot, string seatName)
    {
        try
        {
            await KTask.SetLifetime(seat);
            bool ok = await seat.TrySetPilotAsync(pilot);
            Log.Write(ok ? $"Pilot seated in \"{seatName}\"." : $"Pilot could not sit in \"{seatName}\".");
        }
        catch (Exception ex) { Log.Write($"Pilot seating threw: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- pilot removal

    /// <summary>
    /// Raid over: get the pilot out of its seat the game's own way (TryClearPilotAsync). Removing a
    /// seated pilot outright left the seat's control/stat hooks pointing at a deleted character and
    /// crashed the game's next tick (NullReferenceException).
    /// </summary>
    public static void ReleasePilot(double now)
    {
        _releaseStarted = now;
        _pilotFreeAt = double.NaN;
        if (PilotNpc == null) return;
        try
        {
            var seat = _pilotSeat;
            if (seat != null && seat.HasPilot && ReferenceEquals(seat.Pilot, PilotNpc))
                KTaskExtensions.SkipWait(UnseatAsync(seat));
        }
        catch (Exception ex) { Log.Write($"Pilot unseat failed to start: {ex.Message}"); }
    }

    private static async KTask UnseatAsync(SeatComponent seat)
    {
        try
        {
            await KTask.SetLifetime(seat);
            bool ok = await seat.TryClearPilotAsync();
            Log.Write(ok ? "Pilot left the seat." : "Pilot could not leave the seat.");
        }
        catch (Exception ex) { Log.Write($"Pilot unseat threw: {ex.Message}"); }
    }

    /// <summary>
    /// Call every tick after ReleasePilot. 0 = wait; 1 = pilot is gone (safe to close the ship);
    /// 2 = still seated after 10 s (give up: closing the ship around it could crash the game).
    /// </summary>
    public static int PilotStep(Session server, double now)
    {
        if (PilotNpc == null) return 1;
        bool seated;
        try { seated = PilotNpc.Scene != null && _pilotSeat != null && _pilotSeat.HasPilot && ReferenceEquals(_pilotSeat.Pilot, PilotNpc); }
        catch { seated = false; }
        if (seated)
            return now - _releaseStarted > 10 ? 2 : 0;
        if (double.IsNaN(_pilotFreeAt)) { _pilotFreeAt = now + 1; return 0; } // let the unseat settle a moment
        if (now < _pilotFreeAt) return 0;
        Despawn(server, Spawner(server), PilotNpc);
        Log.Write("Pilot removed.");
        PilotNpc = null;
        _pilotSeat = null;
        _pilotFreeAt = double.NaN;
        return 1;
    }

    // ---------------------------------------------------------------- per tick

    /// <summary>Every server tick while raiding: move and grind.</summary>
    public static void TickRaid(Session server, double now, double dt, Vector3D? shipPos)
    {
        var cfg = ScavengerConfig.Current;
        if (shipPos != null) _shipPos = shipPos.Value;
        if (now - _lastBlockScan > 15)
        {
            _lastBlockScan = now;
            ScanBaseBlocks();
        }
        foreach (var m in Members)
        {
            if (m.Dead || m.Gone || !CheckAlive(m))
                continue;
            if (m.Armed)
                continue; // the game's combat AI has it
            if (!TryPos(m.Npc, out var pos))
                continue;

            if (m.Returning)
            {
                if (RaidBrain.Len(_shipPos - pos) < 8 || shipPos == null)
                {
                    m.Home = m.Gone = true;
                    Log.Write($"{m.Name} made it back aboard with {m.ItemsTaken:0} stolen item(s).");
                    Despawn(server, Spawner(server), m.Npc);
                }
                else MoveToward(m.Npc, pos, _shipPos, cfg.CrewSpeed * 1.3, dt, 0);
                continue;
            }

            if (m.Rifleman)
            {
                m.Post ??= PostFor(m.Index);
                var post = m.Post.Value;
                if (RaidBrain.Len(post - pos) > 0.8) MoveToward(m.Npc, pos, post, cfg.CrewSpeed, dt, 0);
                else Arm(m);
                continue;
            }

            if (m.Target == null || !BlockAlive(m.Target) || now - m.TargetSince > 60)
            {
                m.Target = PickTarget(pos, m);
                m.TargetSince = now;
                m.Stand = null;
                m.Blocked = 0;
                if (m.Target == null) { Hover(m.Npc, pos); continue; }
            }
            if (now >= m.NextLook || m.Stand == null)
            {
                m.NextLook = now + 0.3;
                Look(m, pos, now);
                if (m.Target == null) { Hover(m.Npc, pos); continue; }
            }
            var stand = m.Stand!.Value;
            if (RaidBrain.Len(stand - pos) > 0.35)
            {
                MoveToward(m.Npc, pos, stand, cfg.CrewSpeed, dt, 0);
                continue;
            }
            Face(m.Npc, pos, m.Aim);
            // Only grind what is actually in front of it and within reach of the tool.
            bool inReach = TryBlockPos(m.Target!, out var tpos) && RaidBrain.Len(tpos - (pos + _up * 1.0)) <= cfg.GrindReach + 2.5;
            if (now >= m.NextGrind && m.CanGrind && inReach)
            {
                m.NextGrind = now + 0.5;
                Grind(m, (float)(cfg.GrindRatePerSecond * 0.5));
            }
        }
    }

    /// <summary>
    /// Sight check toward the target (rays at chest and knee height). The first base block in the way
    /// becomes the target - so the crew always starts on the outside and grinds its way in, never
    /// through walls. The crew member hovers just in front of the surface it hit. Terrain or another
    /// grid in the way: go over it; stuck that way for long, give the target up.
    /// </summary>
    private static void Look(Member m, Vector3D pos, double now)
    {
        if (m.Target == null || !TryBlockPos(m.Target, out var bpos)) { m.Target = null; return; }
        RayHit best = default;
        bool any = false;
        foreach (double h in new[] { 1.3, 0.3 })
        {
            var eye = pos + _up * h;
            var aim = bpos + _up * (h - 0.8);
            if (CastFirst(eye, aim + RaidBrain.Norm(aim - eye) * 0.5, ignoreShip: true, out var hit))
            {
                double d = RaidBrain.Len(hit.Pos - eye);
                if (!any || d < best.Dist) { best = hit; best.Dist = d; best.From = eye; best.Height = h; any = true; }
            }
        }
        if (!_firstRayLogged)
        {
            _firstRayLogged = true;
            Log.Write(any ? $"First crew sight ray: hit {(best.Block != null ? $"\"{BlockName(best.Block)}\"" : best.Grid != null ? "a grid" : "terrain")} {best.Dist:0} m away." : "First crew sight ray: no hit.");
        }

        var dirN = RaidBrain.Norm(bpos - pos);
        if (!any)
        {
            // Nothing in the way (or the block has no collider the ray hits): go right up to it.
            m.Aim = bpos;
            m.Stand = bpos - dirN * 2.2;
            m.Blocked = 0;
            m.CanGrind = true;
            return;
        }
        var rayDir = RaidBrain.Norm(best.Pos - best.From);
        bool baseHit = best.Grid != null && _baseGrids.Contains(best.Grid);
        if (baseHit)
        {
            if (best.Block != null && !ReferenceEquals(best.Block, m.Target) && BlockAlive(best.Block))
            {
                m.Target = best.Block;          // a wall is in the way: that's the next job
                m.TargetSince = now;
            }
            m.Aim = best.Pos;
            m.Stand = best.Pos - rayDir * 1.3 - _up * best.Height; // feet go where the eye ray says, minus the eye height
            // A base block we couldn't identify is in the way: never grind the target through it.
            m.CanGrind = best.Block != null || ReferenceEquals(best.Block, m.Target);
            if (best.Block == null && ++m.Blocked > 25) { m.Skip.Add(m.Target!); m.Target = null; m.Stand = null; m.Blocked = 0; }
            else if (best.Block != null) m.Blocked = 0;
            return;
        }
        // Terrain, the ship or someone else's grid in the way: hop over it.
        m.Aim = bpos;
        m.CanGrind = false;
        m.Stand = best.Pos - rayDir * 1.5 - _up * best.Height + _up * 3;
        if (++m.Blocked > 25)
        {
            m.Skip.Add(m.Target);
            m.Target = null;
            m.Stand = null;
            m.Blocked = 0;
        }
    }

    private struct RayHit
    {
        public Vector3D Pos, From;
        public double Dist, Height;
        public Entity? Grid;
        public CubeBlockComponent? Block;
    }

    /// <summary>First solid thing (a grid block or terrain) on the segment; characters and loose objects are ignored.</summary>
    private static bool CastFirst(Vector3D from, Vector3D to, bool ignoreShip, out RayHit hit)
    {
        hit = default;
        var server = _server;
        if (server == null) return false;
        try
        {
            var physics = server.Get<IPhysics>();
            using var buf = KBuffer.Inline16<SweepQueryHit>("ScavengerRay");
            var args = new RayCastArgs { Position = from, Direction = ToF(to - from) };
            physics.CastRay(buf, in args, CollisionPreset.Default);
            CollisionQueryHitsUtils.SortHits(buf, from);
            var dirN = RaidBrain.Norm(to - from);
            foreach (var h in buf)
            {
                var e = Entity.TryGetFromDataEntity((Scene: server.Scene, Entity: h.Body));
                if (e == null) continue;
                if (e.TryGet<CubeGridComponent>() != null)
                {
                    if (ignoreShip && _shipGrids.Contains(e)) continue;
                    CubeBlockComponent? block = null;
                    var gp = e.TryGet<GridPhysicsComponent>();
                    if (gp != null)
                    {
                        block = gp.TryGetArmorBlockFromSubCollider(h.SubCollider, h.Position + dirN * 0.01);
                        block ??= gp.TryGetEntityFromSubCollider(h.SubCollider)?.TryGet<CubeBlockComponent>();
                    }
                    hit = new RayHit { Pos = h.Position, Grid = e, Block = block };
                    return true;
                }
                if (IsTerrain(e))
                {
                    hit = new RayHit { Pos = h.Position };
                    return true;
                }
                // characters (crew, the player), backpacks, floating items: look past them
            }
        }
        catch (Exception ex)
        {
            if (!_rayFailLogged) { _rayFailLogged = true; Log.Write($"Crew sight ray failed: {ex.Message}"); }
        }
        return false;
    }

    private static bool _rayFailLogged;

    private static bool IsTerrain(Entity e)
    {
        foreach (var c in e.Components)
            if (c.GetType().Name.Contains("Voxel")) return true;
        return false;
    }

    private static bool IsDoor(CubeBlockComponent b)
    {
        try
        {
            foreach (var c in b.Entity.Components)
                if (c.GetType().Name.Contains("Door")) return true;
        }
        catch { }
        return false;
    }

    /// <summary>A grinder has its quota: say so (at most one line every 6 s, so a crew doesn't spam) and fly back aboard.</summary>
    private static void HeadBack(Member m)
    {
        m.Returning = true;
        m.Target = null;
        m.Stand = null;
        Log.Write($"{m.Name} has its fill ({m.BlocksGround} blocks, {m.ItemsTaken:0} items) and heads back to the ship.");
        double now = Environment.TickCount64 / 1000.0;
        if (now - _lastFullLine >= 6)
        {
            _lastFullLine = now;
            var lines = ScavengerConfig.Current.FullLines;
            if (lines != null && lines.Length > 0) Say(lines[Rng.Next(lines.Length)]);
        }
    }

    /// <summary>
    /// True when no grinder is still working: all have their fill (gone back or on the way) or are dead.
    /// The riflemen then get recalled with the rest.
    /// </summary>
    public static bool GrindersDone(out string why)
    {
        why = "";
        var grinders = Members.Where(x => !x.Rifleman).ToList();
        if (grinders.Count == 0) return false;
        if (grinders.Any(x => !x.Dead && !x.Gone && !x.Returning)) return false;
        int full = grinders.Count(x => x.Home || x.Returning);
        why = full > 0 ? $"{full} grinder(s) have their fill, {grinders.Count(x => x.Dead)} dead" : "no grinders left";
        return true;
    }

    /// <summary>Every server tick while recalling: survivors fly back to the ship. Returns true when none is left outside.</summary>
    public static bool TickRecall(Session server, Vector3D? shipPos, double dt, bool timeUp)
    {
        var spawner = Spawner(server);
        bool anyLeft = false;
        foreach (var m in Members)
        {
            if (m.Dead || m.Gone || !CheckAlive(m))
                continue;
            bool aboard = timeUp || shipPos == null;
            if (!aboard && TryPos(m.Npc, out var pos))
            {
                var target = shipPos!.Value;
                if (RaidBrain.Len(target - pos) < 8) aboard = true;
                else MoveToward(m.Npc, pos, target, ScavengerConfig.Current.CrewSpeed * 1.5, dt, 0);
            }
            if (aboard) { Despawn(server, spawner, m.Npc); m.Gone = true; }
            else anyLeft = true;
        }
        return !anyLeft;
    }

    /// <summary>Raid over: log the haul, clear the crew list (dead bodies and backpacks stay to the game).</summary>
    public static void Finish(Session server)
    {
        var spawner = Spawner(server);
        foreach (var m in Members)
            if (!m.Dead && !m.Gone) { Despawn(server, spawner, m.Npc); m.Gone = true; }
        // The pilot is NOT removed here: ReleasePilot / PilotStep unseat it first.
        if (Members.Count > 0)
            Log.Write($"Crew summary: {Members.Count} out, {DeadCount} killed, {Members.Sum(x => x.BlocksGround)} block(s) ground away, {Members.Sum(x => x.ItemsTaken):0} item(s) taken.");
        Members.Clear();
        _baseBlocks.Clear();
        _baseDoors.Clear();
        _doorsLogged.Clear();
        _baseGrids = new();
        _shipGrids = new();
        _server = null;
        _firstMoveLogged = _firstGrindLogged = _firstRayLogged = _rayFailLogged = false;
    }

    /// <summary>World changed: forget everything without touching the old session.</summary>
    public static void Forget()
    {
        Members.Clear();
        _baseBlocks.Clear();
        _baseDoors.Clear();
        _doorsLogged.Clear();
        _baseGrids = new();
        _shipGrids = new();
        _server = null;
        _lootPool = null;
        _firstMoveLogged = _firstGrindLogged = _firstRayLogged = _rayFailLogged = false;
        PilotNpc = null;
        _pilotSeat = null;
        _releaseStarted = _pilotFreeAt = double.NaN;
    }

    // ---------------------------------------------------------------- grinding

    private static void Grind(Member m, float amount)
    {
        var block = m.Target!;
        try
        {
            float change = -amount;
            using var buffer = KBuffer.Inline16<ItemAmount>("ScavengerGrind");
            block.GetItemsDelta(buffer, ref change);
            block.ChangeBuildProgress(change);
            block.DrainPrepaidItems(buffer);
            var inv = InventoryOf(m.Npc);
            foreach (var ia in buffer)
            {
                var amt = FixedPoint.Abs(ia.Amount);
                if (amt <= 0) continue;
                var added = inv != null ? inv.AddItemByDef(ia.Item, null, amt) : default;
                m.ItemsTaken += (double)added;
            }
            if (!_firstGrindLogged)
            {
                _firstGrindLogged = true;
                Log.Write($"First grind: \"{BlockName(block)}\" now {block.EffectiveBuildProgress:P0}, inventory {(inv != null ? "ok" : "MISSING")}.");
            }
            if (block.EffectiveBuildProgress <= 0.001f || block.Entity.Scene == null)
            {
                m.BlocksGround++;
                if (m.BlocksGround <= 3 || m.BlocksGround % 10 == 0)
                    Log.Write($"{m.Name} ground away \"{BlockName(block)}\" ({m.BlocksGround}/{m.Quota}).");
                m.Target = null;
                if (m.BlocksGround >= m.Quota) HeadBack(m);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Grind failed on \"{BlockName(block)}\": {ex.Message}");
            m.Target = null;
        }
    }

    private static void ScanBaseBlocks()
    {
        var list = new List<CubeBlockComponent>();
        foreach (var g in _baseGrids)
        {
            try
            {
                if (g.Scene == null) continue;
                g.TryGet<CubeGridComponent>()?.VisitAllBlocksWithComponent<CubeBlockComponent>(b => list.Add(b), includeSubgrids: false);
            }
            catch { }
        }
        _baseBlocks = list;
        _baseDoors = list.Where(IsDoor).ToList();
    }

    /// <summary>
    /// What to work on next: a door the crew member can actually see (nothing in front of it) within
    /// DoorSightRange, else a block near it that few others are on. Look() then swaps in whatever
    /// base block is really in front, so work always starts at the outside.
    /// </summary>
    private static CubeBlockComponent? PickTarget(Vector3D pos, Member m)
    {
        var cfg = ScavengerConfig.Current;
        var eye = pos + _up * 1.3;
        foreach (var door in _baseDoors
                     .Where(d => BlockAlive(d) && !m.Skip.Contains(d) && TryBlockPos(d, out var dp) && RaidBrain.Len(dp - pos) <= cfg.DoorSightRange)
                     .OrderBy(d => TryBlockPos(d, out var dp) ? RaidBrain.Len(dp - pos) : double.MaxValue)
                     .Take(4))
        {
            if (!TryBlockPos(door, out var dp)) continue;
            if (Members.Count(x => !x.Dead && !x.Gone && ReferenceEquals(x.Target, door)) >= 3) continue;
            if (CastFirst(eye, dp + RaidBrain.Norm(dp - eye) * 0.5, ignoreShip: true, out var hit) && ReferenceEquals(hit.Block, door))
            {
                if (_doorsLogged.Add(door)) Log.Write($"{m.Name} spotted a door (\"{BlockName(door)}\") and goes for it.");
                return door;
            }
        }

        CubeBlockComponent? best = null;
        double bestScore = double.MaxValue;
        int samples = Math.Min(_baseBlocks.Count, 60);
        for (int i = 0; i < samples; i++)
        {
            var b = _baseBlocks[Rng.Next(_baseBlocks.Count)];
            if (m.Skip.Contains(b) || !BlockAlive(b) || !TryBlockPos(b, out var bp)) continue;
            int crowd = Members.Count(x => !x.Dead && !x.Gone && ReferenceEquals(x.Target, b));
            double score = RaidBrain.Len(bp - pos) + crowd * 15;
            if (score < bestScore) { bestScore = score; best = b; }
        }
        return best;
    }

    private static bool BlockAlive(CubeBlockComponent b)
    {
        try { return b.Entity.Scene != null && b.EffectiveBuildProgress > 0.001f; }
        catch { return false; }
    }

    private static bool TryBlockPos(CubeBlockComponent b, out Vector3D pos)
    {
        pos = default;
        try { pos = b.Entity.Data.GetWorldTransform().Position; return true; }
        catch { return false; }
    }

    // ---------------------------------------------------------------- movement

    /// <summary>Glide toward a point (a jetpack-style move written straight into the transform).</summary>
    private static void MoveToward(Entity npc, Vector3D pos, Vector3D target, double speed, double dt, double stopShort)
    {
        var to = target - pos;
        double d = RaidBrain.Len(to);
        if (d < 1e-3) return;
        double step = Math.Min(speed * dt, Math.Max(0, d - stopShort));
        var next = pos + to * (step / d);
        try
        {
            var rot = Quaternion.CreateFromForwardUp(ToF(to * (1 / d)), ToF(UpFor(npc, to)));
            Place(npc, new WorldTransform(next, rot));
            if (!_firstMoveLogged)
            {
                _firstMoveLogged = true;
                Log.Write($"First crew move: {d:0} m to go, step {step:0.00} m.");
            }
        }
        catch (Exception ex) { Log.Write($"Crew move failed: {ex.Message}"); }
    }

    private static void Face(Entity npc, Vector3D pos, Vector3D target)
    {
        var to = target - pos;
        if (RaidBrain.Len(to) < 0.2) return;
        try { Place(npc, new WorldTransform(pos, Quaternion.CreateFromForwardUp(ToF(RaidBrain.Norm(to)), ToF(UpFor(npc, to))))); }
        catch { }
    }

    private static void Hover(Entity npc, Vector3D pos)
    {
        try { Place(npc, new WorldTransform(pos, npc.Data.GetWorldTransform().Orientation)); } catch { }
    }

    /// <summary>
    /// Move a character: Teleport (flags the move so replication applies it), and zero its body
    /// velocity so gravity/physics doesn't build up against the plugin's positioning.
    /// </summary>
    private static void Place(Entity npc, WorldTransform wt)
    {
        npc.Data.Teleport(in wt);
        if (npc.Data.Has<RigidBodyData>())
        {
            ref var body = ref npc.Data.GetWritePtr<RigidBodyData>();
            body.LinearVelocity = default;
        }
    }

    /// <summary>The NPC's current up, unless it is (nearly) parallel to the direction of travel.</summary>
    private static Vector3D UpFor(Entity npc, Vector3D dir)
    {
        var up = new Vector3D(0, 1, 0);
        try { up = ToD(Vector3.Transform(Vector3.UnitY, npc.Data.GetWorldTransform().Orientation)); } catch { }
        var n = RaidBrain.Norm(dir);
        if (Math.Abs(RaidBrain.Dot(up, n)) > 0.95)
            up = RaidBrain.Norm(RaidBrain.Cross(n, new Vector3D(1, 0, 0)));
        return up;
    }

    // ---------------------------------------------------------------- life, inventory, loot

    private static bool CheckAlive(Member m)
    {
        bool alive;
        try
        {
            alive = m.Npc.Scene != null;
            if (alive)
                foreach (var c in m.Npc.Components)
                    if (c is CharacterLifeComponent life) { alive = life.IsAlive; break; }
        }
        catch { alive = false; }
        if (!alive && !m.Dead)
        {
            m.Dead = true;
            Log.Write($"{m.Name} killed ({DeadCount}/{Members.Count}); carried {m.ItemsTaken:0} stolen item(s).");
        }
        return alive;
    }

    private static bool TryPos(Entity e, out Vector3D pos)
    {
        pos = default;
        try { pos = e.Data.GetWorldTransform().Position; return true; }
        catch { return false; }
    }

    private static InventoryComponent? InventoryOf(Entity npc)
    {
        foreach (var c in npc.Components)
            if (c is InventoryComponent inv) return inv;
        return null;
    }

    private static List<ItemDefinition>? _lootPool;

    private static void AddRandomLoot(Entity npc)
    {
        var inv = InventoryOf(npc);
        if (inv == null) return;
        var cfg = ScavengerConfig.Current;
        var pool = _lootPool ??= BuildLootPool();
        if (pool.Count == 0) return;
        int n = Rng.Next(Math.Min(cfg.MinRandomLootStacks, cfg.MaxRandomLootStacks), Math.Max(cfg.MinRandomLootStacks, cfg.MaxRandomLootStacks) + 1);
        for (int i = 0; i < n; i++)
        {
            var def = pool[Rng.Next(pool.Count)];
            try { inv.AddItem(new ItemStack(def, Rng.Next(1, 16))); }
            catch (Exception ex) { Log.Write($"Loot add failed: {ex.Message}"); return; }
        }
    }

    /// <summary>Ores, parts and consumables the economy knows a price for.</summary>
    private static List<ItemDefinition> BuildLootPool()
    {
        var list = new List<ItemDefinition>();
        try
        {
            var econ = Singleton<DefinitionManager>.Instance.GetConfiguration<EconomyConfiguration>();
            foreach (var kv in econ.DefaultItemPrices)
            {
                var t = kv.Key.Type;
                if (t.HasFlag(ItemTypes.Quest) || t.HasFlag(ItemTypes.Datapad) || t.HasFlag(ItemTypes.BlockSchematic))
                    continue;
                if (t.HasFlag(ItemTypes.Ore) || t.HasFlag(ItemTypes.Component) || t.HasFlag(ItemTypes.Material) || t.HasFlag(ItemTypes.Consumable))
                    list.Add(kv.Key);
            }
        }
        catch (Exception ex) { Log.Write($"Loot pool failed: {ex.Message}"); }
        Log.Write($"Random loot pool: {list.Count} item types.");
        return list;
    }

    private static void Despawn(Session server, NPCSpawnerSessionComponent? spawner, Entity npc)
    {
        try
        {
            if (npc.Scene == null) return;
            if (spawner != null) spawner.DespawnNPC(new NPCSpawnerSessionComponent.SpawnedNPC(npc));
            else server.MarkEntityForClose(npc);
        }
        catch (Exception ex) { Log.Write($"NPC despawn failed: {ex.Message}"); }
    }

    private static string BlockName(CubeBlockComponent b) { try { return b.Definition.UIData.Name.ToString() ?? ""; } catch { return "block"; } }

    private static Vector3D ToD(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 ToF(Vector3D v) => new((float)v.X, (float)v.Y, (float)v.Z);
}
