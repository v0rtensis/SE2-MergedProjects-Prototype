using Keen.VRage.Library.Mathematics;

namespace SE2HostileScavengers;

public enum RaidPhase { Idle, Spawning, Approaching, Raiding, Recalling, Leaving }

/// <summary>Why a raid is ending.</summary>
public enum RaidOutcome { None, Repelled, Haul, Dismissed }

/// <summary>
/// One raid as plain data: schedule, the ship's flight (spawn 10 km out, approach avoiding obstacles,
/// hold near the base, leave), and when the raid is over. No game types - the Game\ side feeds it
/// positions, crew counts and ship damage, and applies the velocities it returns.
/// </summary>
public sealed class RaidBrain
{
    public RaidPhase Phase { get; private set; } = RaidPhase.Idle;
    public RaidOutcome Outcome { get; private set; }
    public double Now { get; private set; }
    public double PhaseStart { get; private set; }
    public double SpawnTime { get; private set; }

    private readonly Random _rng = new();
    private double _nextRaidAt = double.NaN;
    private double _lastRaidStart = double.NegativeInfinity;
    private Vector3D _base, _up, _east, _north, _approachDir, _exitDir;
    private double _raidEnd;

    /// <summary>(speaker title, line). Leader for the approach, Crew for combat and loot lines.</summary>
    public Action<string, string> Say = (_, _) => { };
    private void Leader(string line) => Say(Cfg.LeaderTitle, line);
    private void Crew(string line) => Say(Cfg.CrewTitle, line);
    public Action<string> Trace = _ => { };

    private static ScavengerConfig Cfg => ScavengerConfig.Current;

    /// <summary>Obstacles (asteroids, other grids, the base itself) as bounding spheres. Set by the game side.</summary>
    public List<(Vector3D Centre, double Radius)> Obstacles = new();
    public double ShipRadius = 60;
    public double BaseRadius;
    public Vector3D BaseCentre => _base;

    // ---------------------------------------------------------------- schedule

    /// <summary>Advance the clock (seconds). True when an automatic raid should start now.</summary>
    public bool Clock(double now)
    {
        Now = now;
        if (double.IsNaN(_nextRaidAt))
            _nextRaidAt = now + Math.Max(Cfg.FirstRaidMinutes, 0) * 60;
        return Phase == RaidPhase.Idle && Cfg.Enabled && now >= _nextRaidAt;
    }

    public double MinutesToNextRaid => Math.Max(0, _nextRaidAt - Now) / 60;

    /// <summary>Manual summon: ignores the schedule (testing), but the next automatic raid still respects the hourly minimum.</summary>
    public void SummonNow() { if (Phase == RaidPhase.Idle) _nextRaidAt = Now; }

    /// <summary>A world was (re)loaded: start the schedule from scratch.</summary>
    public void ResetSchedule() { _nextRaidAt = double.NaN; }

    // ---------------------------------------------------------------- lifecycle

    /// <summary>A raid on the base at <paramref name="basePos"/> begins. Returns the spawn point.</summary>
    public Vector3D BeginRaid(Vector3D basePos, Vector3D up)
    {
        _base = basePos;
        _up = Norm(up);
        var any = Math.Abs(_up.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
        _east = Norm(Cross(any, _up));
        _north = Cross(_up, _east);
        // A spawn bearing whose spawn point is clear of known obstacles.
        double a = _rng.NextDouble() * Math.PI * 2;
        for (int tries = 0; tries < 16; tries++)
        {
            double cand = a + tries * (Math.PI * 2 / 16);
            var p = SpawnPoint(cand);
            bool clear = true;
            foreach (var (c, r) in Obstacles)
                if (Len(p - c) < r + ShipRadius + Cfg.AvoidMargin * 2) { clear = false; break; }
            if (clear) { a = cand; break; }
        }
        _approachDir = Horizontal(a);
        _lastRaidStart = Now;
        Outcome = RaidOutcome.None;
        SetPhase(RaidPhase.Spawning);
        Leader(Pick(Cfg.ArrivalLines));
        return SpawnPoint(a);
    }

    private Vector3D SpawnPoint(double a) => _base + Horizontal(a) * Cfg.SpawnDistance + _up * Cfg.SpawnAltitude;

    public void Spawned()
    {
        SpawnTime = Now; _saidCloseIn = _saidFinal = false; _stallBest = double.MaxValue; _stallSince = Now; _holdAt = null;
        _finalSince = double.NaN;
        _park = PickParkingSpot();
        SetPhase(RaidPhase.Approaching);
    }

    /// <summary>
    /// The one spot the ship flies straight at and parks: on its approach bearing, DeployDistance off the
    /// base's edge. Fixed for the whole raid (a spot recomputed from the ship's current bearing slid round
    /// the base whenever avoidance nudged the ship, and the ship circled after it). If another grid or an
    /// asteroid sits on that spot, swing the bearing up to 90 degrees either way for a clear one.
    /// </summary>
    private Vector3D PickParkingSpot()
    {
        double a0 = Math.Atan2(Dot(_approachDir, _north), Dot(_approachDir, _east));
        // Random per raid, so the ship doesn't always park in the same place.
        double dist = Lerp(Cfg.DeployDistance, Math.Max(Cfg.DeployDistance, Cfg.DeployDistanceMax), _rng.NextDouble());
        double height = Lerp(Cfg.HoldAltitude, Math.Max(Cfg.HoldAltitude, Cfg.HoldAltitudeMax), _rng.NextDouble());
        // The distance is a straight line from the base's edge, height included (it used to be measured
        // flat, so a high spot ended up much further away: 192 m out + 114 m up was 237 m in practice).
        double slant = BaseRadius + Math.Max(dist, ShipRadius + 20);
        double up = Math.Min(height + ShipRadius * 0.3, slant * 0.8);
        double standoff = Math.Sqrt(slant * slant - up * up);
        Vector3D Spot(double a) => _base + Horizontal(a) * standoff + _up * up;
        for (int i = 0; i <= 12; i++)
        {
            double off = (i % 2 == 1 ? 1 : -1) * ((i + 1) / 2) * (Math.PI / 24); // 0, +7.5, -7.5, +15 ... +-45 deg
            if (i > 12) break;
            var p = Spot(a0 + off * 2);
            bool clear = true;
            foreach (var (c, r) in Obstacles)
            {
                if (IsBaseSphere(c, r)) continue;
                if (Len(p - c) < r + ShipRadius + 15) { clear = false; break; }
            }
            if (clear)
            {
                Trace($"Parking spot {slant - BaseRadius:0} m off the base edge, {up:0} m up, bearing swung {off * 2 * 180 / Math.PI:0} deg.");
                return p;
            }
        }
        Trace("No clear parking spot found; using the straight-in one.");
        return Spot(a0);
    }

    /// <summary>How far out the leaving ship is removed: further when it fled or got away (players can chase it), not when dismissed.</summary>
    public double LeaveDistance => Outcome == RaidOutcome.Dismissed ? Cfg.DespawnDistance : Math.Max(Cfg.DespawnDistance, Cfg.EscapeDespawnDistance);

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private bool IsBaseSphere(Vector3D c, double r) => Len(c - _base) < 1 && Math.Abs(r - BaseRadius) < 1;
    private Vector3D? _park;
    private double _finalSince = double.NaN;
    private double _stallBest = double.MaxValue, _stallSince;
    /// <summary>Where the ship holds while raiding when it deployed short of its stop point (stall/timeout).</summary>
    private Vector3D? _holdAt;
    private bool _saidCloseIn, _saidFinal, _saidParting;

    /// <summary>Raid could not start or the ship vanished: go idle and schedule the next one.</summary>
    public void Abort(string why)
    {
        Trace($"Raid aborted: {why}");
        Despawned();
    }

    public void Despawned()
    {
        ScheduleNext();
        SetPhase(RaidPhase.Idle);
    }

    /// <summary>Crew is out: raid clock starts.</summary>
    public void Deployed()
    {
        _raidEnd = Now + Cfg.MaxRaidMinutes * 60;
        SetPhase(RaidPhase.Raiding);
        Leader(Pick(Cfg.DeployLines));
    }

    /// <summary>
    /// Raid bookkeeping, a few times a second while raiding. Returns true when the crew should be
    /// recalled (and says why).
    /// </summary>
    public bool UpdateRaid(int crewTotal, int crewDead, double shipDamageFraction, bool shipGone)
    {
        if (Phase is not (RaidPhase.Raiding or RaidPhase.Approaching))
            return false;
        bool graceOver = Now - SpawnTime >= Cfg.DamageGraceSeconds;
        string? why = null;
        if (shipGone)
            why = "ship destroyed";
        else if (graceOver && shipDamageFraction >= Cfg.RepelShipDamageFraction)
            why = $"ship {shipDamageFraction:P0} damaged";
        else if (crewTotal > 0 && crewDead >= Math.Ceiling(crewTotal * Cfg.RepelKillFraction - 1e-9))
            why = $"{crewDead}/{crewTotal} crew killed";

        if (why != null)
        {
            Trace($"Repelled: {why}.");
            EndRaid(RaidOutcome.Repelled, Pick(Cfg.RepelledLines), Cfg.CrewTitle);
            return true;
        }
        if (Phase == RaidPhase.Raiding && Now >= _raidEnd)
        {
            Trace("Raid time is up.");
            EndRaid(RaidOutcome.Haul, Pick(Cfg.HaulLines), Cfg.CrewTitle);
            return true;
        }
        return false;
    }

    /// <summary>Every grinder has its fill (or is dead): call it a haul and leave.</summary>
    public void EndHaul(string reason)
    {
        if (Phase != RaidPhase.Raiding) return;
        Trace($"Raid over: {reason}.");
        EndRaid(RaidOutcome.Haul, Pick(Cfg.HaulLines), Cfg.CrewTitle);
    }

    /// <summary>Player pressed dismiss: everyone leaves at once, quietly.</summary>
    public void Dismiss()
    {
        if (Phase is RaidPhase.Approaching or RaidPhase.Raiding)
            EndRaid(RaidOutcome.Dismissed, "Scavengers dismissed.", Cfg.Title);
    }

    private void EndRaid(RaidOutcome outcome, string line, string speaker)
    {
        Outcome = outcome;
        SetPhase(RaidPhase.Recalling);
        Say(speaker, line);
    }

    /// <summary>Survivors are aboard (or out of time): the ship leaves.</summary>
    public void StartLeaving(Vector3D shipPos)
    {
        var away = shipPos - _base;
        var flat = away - _up * Dot(away, _up);
        _exitDir = Norm((Len(flat) > 1 ? Norm(flat) : _approachDir) + _up * 0.35);
        _saidParting = false;
        SetPhase(RaidPhase.Leaving);
    }

    // ---------------------------------------------------------------- flight

    /// <summary>The point the ship stops at: on the approach side, just inside DeployDistance of the base's edge.</summary>
    public Vector3D HoldPoint(Vector3D shipPos)
    {
        if (_holdAt != null) return _holdAt.Value;
        if (_park != null) return _park.Value;
        var rel = shipPos - _base;
        var flat = rel - _up * Dot(rel, _up);
        var dir = Len(flat) > 1 ? Norm(flat) : _approachDir;
        // BaseRadius covers every base grid, so this keeps the hull DeployDistance clear of the base.
        double standoff = BaseRadius + Math.Max(Cfg.DeployDistance, ShipRadius + 20);
        return _base + dir * standoff + _up * (Cfg.HoldAltitude + ShipRadius * 0.3);
    }

    /// <summary>Distance from the ship to the base's bounding sphere edge.</summary>
    public double DistanceToBase(Vector3D shipPos) => Math.Max(0, Len(shipPos - _base) - BaseRadius);

    /// <summary>True once the ship is close enough (or has tried long enough) to put the crew out.</summary>
    public bool ReadyToDeploy(Vector3D shipPos)
    {
        if (Phase != RaidPhase.Approaching) return false;
        double toBase = DistanceToBase(shipPos);
        bool close = Len(shipPos - HoldPoint(shipPos)) < 25;
        if (close) return true;

        // Stalled near the base (something it steers around keeps it out, seen: jittering at 320 m):
        // no 5 m of progress toward the hold point for StallSeconds -> deploy from where it is.
        double toHold = Len(shipPos - HoldPoint(shipPos));
        if (toHold < _stallBest - 5) { _stallBest = toHold; _stallSince = Now; }
        bool near = toBase <= Cfg.StallDeployDistance;
        if (near && Now - _stallSince > Cfg.StallSeconds)
        {
            Trace($"Ship stalled {toBase:0} m from the base edge ({toHold:0} m from its stop point); deploying from here.");
            _holdAt = shipPos;
            return true;
        }

        // Inside 600 m of the base for 75 s without parking: deploy from here.
        if (toBase <= 600) { if (double.IsNaN(_finalSince)) _finalSince = Now; }
        if (!double.IsNaN(_finalSince) && Now - _finalSince > 75)
        {
            Trace($"Ship has been near the base for 75 s without parking ({toBase:0} m off, {toHold:0} m from its spot); deploying from here.");
            _holdAt = shipPos;
            return true;
        }

        bool timedOut = Now - PhaseStart > Cfg.ApproachTimeoutSeconds;
        if (timedOut) { Trace($"Approach timed out {toBase:0} m from the base; deploying from here."); _holdAt = shipPos; }
        return timedOut;
    }

    /// <summary>
    /// Desired world velocity and nose direction for the ship. Returns false when the ship should
    /// be despawned (it has left).
    /// </summary>
    public bool Steer(Vector3D pos, out Vector3D velocity, out Vector3D forward, out Vector3D up)
    {
        up = _up;
        velocity = default;
        forward = default;
        switch (Phase)
        {
            case RaidPhase.Approaching:
            {
                double toBase = DistanceToBase(pos);
                if (!_saidCloseIn && toBase <= Cfg.CloseInDistance && toBase > Cfg.FinalApproachDistance)
                {
                    _saidCloseIn = true;
                    Leader(Pick(Cfg.CloseInLines));
                }
                if (!_saidFinal && toBase <= Cfg.FinalApproachDistance)
                {
                    _saidFinal = _saidCloseIn = true;
                    Leader(Pick(Cfg.FinalApproachLines));
                }
                var target = HoldPoint(pos);
                var to = target - pos;
                double d = Len(to);
                // Straight at the parking spot; brake smoothly over the last few hundred metres.
                double speed = d > 600 ? Cfg.CruiseSpeed : Math.Max(4, Math.Min(Cfg.FinalApproachSpeed, d * 0.25));
                velocity = Avoid(pos, Norm(to) * speed, Cfg.CruiseSpeed, ignoreBase: d < 600, margin: d < 1000 ? 15 : Cfg.AvoidMargin);
                forward = d > 50 ? velocity : _base - pos;
                return true;
            }
            case RaidPhase.Raiding:
            case RaidPhase.Recalling:
            {
                // Hold position, nose toward the base.
                var to = (_holdAt ?? HoldPoint(pos)) - pos;
                velocity = Len(to) > 3 ? Clamp(to * 0.3, 5) : default;
                forward = _base - pos;
                return true;
            }
            case RaidPhase.Leaving:
            {
                double ramp = Math.Min(1, 0.15 + (Now - PhaseStart) / 8);
                // One parting line from the leader once they are DepartureLineDistance out: bitter if
                // they were beaten off, smug if they got away with their haul. Nothing if dismissed.
                if (!_saidParting && DistanceToBase(pos) >= Cfg.DepartureLineDistance)
                {
                    _saidParting = true;
                    if (Outcome == RaidOutcome.Repelled) Leader(Pick(Cfg.BeatenLines));
                    else if (Outcome == RaidOutcome.Haul) Leader(Pick(Cfg.GotAwayLines));
                }
                double speed = Outcome == RaidOutcome.Repelled ? Cfg.FleeSpeed : Cfg.CruiseSpeed;
                velocity = Avoid(pos, _exitDir * speed * ramp, speed, ignoreBase: false);
                forward = velocity;
                return Len(pos - _base) < LeaveDistance;
            }
            default:
                return true;
        }
    }

    /// <summary>Bend a velocity around obstacle spheres (push out when inside, sidestep when heading into one).</summary>
    private Vector3D Avoid(Vector3D pos, Vector3D velocity, double maxSpeed, bool ignoreBase, double margin = double.NaN)
    {
        if (double.IsNaN(margin)) margin = Cfg.AvoidMargin;
        double speed = Len(velocity);
        foreach (var (c, r) in Obstacles)
        {
            if (ignoreBase && IsBaseSphere(c, r))
                continue; // the final approach is allowed to close on the base itself
            double clearance = r + ShipRadius + margin;
            var away = pos - c;
            double dist = Len(away);
            if (dist < 1e-3) continue;
            var awayN = away * (1 / dist);
            if (dist < clearance)
            {
                double depth = (clearance - dist) / Math.Max(1, margin);
                double toward = -Dot(velocity, awayN);
                if (toward > 0) velocity += awayN * toward;
                velocity += awayN * Math.Min(maxSpeed, 5 + depth * maxSpeed * 0.5);
                continue;
            }
            if (speed < 0.5) continue;
            var dir = velocity * (1 / speed);
            double along = Dot(c - pos, dir);
            double horizon = speed * Cfg.AvoidLookAheadSeconds + clearance;
            if (along <= 0 || along > horizon) continue;
            var miss = pos + dir * along - c;
            double missDist = Len(miss);
            if (missDist >= clearance) continue;
            var side = missDist > 1 ? miss * (1 / missDist) : Norm(Cross(dir, _up));
            if (Len(side) < 0.5) side = Norm(Cross(dir, new Vector3D(0, 1, 0)));
            double urgency = 1 - along / horizon;
            double need = (clearance - missDist) / clearance;
            velocity += side * speed * (0.5 + urgency) * (0.5 + need);
        }
        return Clamp(velocity, maxSpeed);
    }

    // ---------------------------------------------------------------- helpers

    private void SetPhase(RaidPhase p)
    {
        Trace($"Phase {Phase} -> {p}");
        Phase = p;
        PhaseStart = Now;
    }

    private void ScheduleNext()
    {
        double min = Math.Max(1, Cfg.MinMinutesBetweenRaids);
        double mins = min + Math.Max(0, Cfg.MaxMinutesBetweenRaids - min) * _rng.NextDouble();
        // Never sooner than MinMinutesBetweenRaids after the last raid STARTED (manual ones included).
        _nextRaidAt = Math.Max(Now + 60, _lastRaidStart + mins * 60);
        Trace($"Next raid in {(_nextRaidAt - Now) / 60:0.0} min.");
    }

    public string Pick(string[]? lines) => lines == null || lines.Length == 0 ? "" : lines[_rng.Next(lines.Length)] ?? "";
    public int Next(int min, int maxInclusive) => _rng.Next(Math.Min(min, maxInclusive), Math.Max(min, maxInclusive) + 1);
    public double NextDouble() => _rng.NextDouble();

    private Vector3D Horizontal(double a) => _east * Math.Cos(a) + _north * Math.Sin(a);

    public static double Dot(Vector3D a, Vector3D b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vector3D Cross(Vector3D a, Vector3D b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static double Len(Vector3D a) => Math.Sqrt(Dot(a, a));
    public static Vector3D Norm(Vector3D a) { double l = Len(a); return l < 1e-9 ? new Vector3D(0, 0, 0) : a * (1 / l); }
    public static Vector3D Clamp(Vector3D v, double max) { double l = Len(v); return l > max ? v * (max / l) : v; }
}
