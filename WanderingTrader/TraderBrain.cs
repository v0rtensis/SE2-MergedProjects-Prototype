using Keen.VRage.Library.Mathematics;

namespace SE2WanderingTrader;

public enum TraderPhase { Idle, Spawning, Approaching, Visiting, Leaving, Fleeing }

/// <summary>
/// The trader's visit as plain data: where to spawn, which way to fly each tick, what to say and when
/// to despawn. No game types - the Game\ side feeds it positions and applies the velocities.
/// </summary>
public sealed class TraderBrain
{
    public TraderPhase Phase { get; private set; } = TraderPhase.Idle;
    public double Now { get; private set; }

    private readonly Random _rng = new();
    private double _nextVisitAt = double.NaN;
    private Vector3D _base, _up, _east, _north;
    private double _orbitAngle, _orbitDir = 1, _visitEnd, _phaseStart;
    private bool _reminded;
    private Vector3D _exitDir;

    public Action<string> Say = _ => { };
    public Action<string> Trace = _ => { };

    private static TraderConfig Cfg => TraderConfig.Current;

    /// <summary>Advance the clock (seconds). Returns true when it's time to start a visit.</summary>
    public bool Clock(double now)
    {
        Now = now;
        if (double.IsNaN(_nextVisitAt))
            _nextVisitAt = now + Cfg.FirstVisitMinutes * 60;
        return Phase == TraderPhase.Idle && Cfg.Enabled && now >= _nextVisitAt;
    }

    public void SummonNow() { if (Phase == TraderPhase.Idle) _nextVisitAt = Now; }
    public double SecondsToNextVisit => Math.Max(0, _nextVisitAt - Now);

    /// <summary>A visit is starting at a base. Returns the spawn point.</summary>
    public Vector3D BeginVisit(Vector3D basePos, Vector3D up)
    {
        _base = basePos;
        _up = Norm(up);
        // Any horizontal frame around "up".
        var any = Math.Abs(_up.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
        _east = Norm(Cross(any, _up));
        _north = Cross(_up, _east);
        // Pick a spawn bearing whose spawn point is clear of known obstacles (asteroids, stations).
        double a = _rng.NextDouble() * Math.PI * 2;
        for (int tries = 0; tries < 16; tries++)
        {
            double cand = a + tries * (Math.PI * 2 / 16);
            var p = _base + Horizontal(cand) * Cfg.SpawnDistance + _up * Cfg.SpawnAltitude;
            bool clear = true;
            foreach (var (c, r) in Obstacles)
                if (Len(p - c) < r + ShipRadius + Cfg.AvoidMargin * 2) { clear = false; break; }
            if (clear) { a = cand; break; }
        }
        _orbitAngle = a;
        _orbitDir = _rng.Next(2) == 0 ? 1 : -1;
        SetPhase(TraderPhase.Spawning);
        return _base + Horizontal(a) * Cfg.SpawnDistance + _up * Cfg.SpawnAltitude;
    }

    public void Spawned() => SetPhase(TraderPhase.Approaching);

    /// <summary>Spawning failed or the ship vanished: go idle and try again later.</summary>
    public void Abort(string why)
    {
        Trace($"Visit aborted: {why}");
        ScheduleNext();
        SetPhase(TraderPhase.Idle);
    }

    public void Despawned()
    {
        ScheduleNext();
        SetPhase(TraderPhase.Idle);
    }

    /// <summary>Player asked it to go (key) - polite departure.</summary>
    public void Dismiss()
    {
        if (Phase is TraderPhase.Approaching or TraderPhase.Visiting)
            StartLeaving(Pick(Cfg.DepartureLines), TraderPhase.Leaving);
    }

    /// <summary>The ship or pilot was attacked.</summary>
    public void Attacked()
    {
        if (Phase is TraderPhase.Approaching or TraderPhase.Visiting or TraderPhase.Leaving)
            StartLeaving(Pick(Cfg.FleeLines), TraderPhase.Fleeing);
    }

    /// <summary>Obstacles near the ship (asteroids, other grids) as bounding spheres. Set by the game side.</summary>
    public List<(Vector3D Centre, double Radius)> Obstacles = new();
    /// <summary>Orbit radius: the configured one, or wider so a big ship clears a big base.</summary>
    private double OrbitR => Math.Max(Math.Max(20, Cfg.OrbitRadius), BaseRadius + ShipRadius + Cfg.AvoidMargin + 50);

    /// <summary>The trader ship's own bounding radius (m).</summary>
    public double ShipRadius = 150;
    /// <summary>Bounding radius of the base being visited; the orbit keeps clear of it.</summary>
    public double BaseRadius;

    /// <summary>
    /// Bend <paramref name="velocity"/> around obstacle spheres: push away from anything inside the
    /// clearance, and steer sideways from anything the current heading would pass through soon.
    /// </summary>
    private Vector3D Avoid(Vector3D pos, Vector3D velocity, double maxSpeed)
    {
        double speed = Len(velocity);
        foreach (var (c, r) in Obstacles)
        {
            double clearance = r + ShipRadius + Cfg.AvoidMargin;
            var away = pos - c;
            double dist = Len(away);
            if (dist < 1e-3) continue;
            var awayN = away * (1 / dist);

            // 1. Too close: push straight out, and cancel any motion toward it.
            if (dist < clearance)
            {
                double depth = (clearance - dist) / Math.Max(1, Cfg.AvoidMargin);
                double toward = -Dot(velocity, awayN);
                if (toward > 0) velocity += awayN * toward;
                velocity += awayN * Math.Min(maxSpeed, 5 + depth * maxSpeed * 0.5);
                continue;
            }

            // 2. Look ahead along the heading: would we pass inside the clearance soon?
            if (speed < 0.5) continue;
            var dir = velocity * (1 / speed);
            double along = Dot(c - pos, dir);
            double horizon = speed * Cfg.AvoidLookAheadSeconds + clearance;
            if (along <= 0 || along > horizon) continue;
            var closest = pos + dir * along;
            var miss = closest - c;
            double missDist = Len(miss);
            if (missDist >= clearance) continue;
            // Sidestep: away from the centre, perpendicular to the heading (pick any side if dead-on).
            var side = missDist > 1 ? miss * (1 / missDist) : Norm(Cross(dir, _up));
            if (Len(side) < 0.5) side = Norm(Cross(dir, new Vector3D(0, 1, 0)));
            double urgency = 1 - along / horizon;                 // nearer = stronger
            double need = (clearance - missDist) / clearance;      // deeper = stronger
            velocity += side * speed * (0.5 + urgency) * (0.5 + need);
        }
        return Clamp(velocity, maxSpeed);
    }

    /// <summary>Set by the game side each tick: is a player within <see cref="TraderConfig.PlayerHoldDistance"/>?</summary>
    public bool PlayerNear;
    /// <summary>True while the ship is stopped for a nearby player.</summary>
    public bool Holding { get; private set; }
    private bool _holdAnnounced;
    private double _holdTime;

    public bool CanBeAttacked => (Phase is TraderPhase.Approaching or TraderPhase.Visiting or TraderPhase.Leaving)
                                 && Now - SpawnTime >= Cfg.DamageGraceSeconds;
    public double SpawnTime { get; private set; }

    /// <summary>
    /// Desired world velocity (m/s) and nose direction for the ship at <paramref name="pos"/>.
    /// Returns false when the ship should be despawned now.
    /// </summary>
    public bool Steer(Vector3D pos, double dt, out Vector3D velocity, out Vector3D forward, out Vector3D up)
    {
        up = _up;
        velocity = default;
        forward = Horizontal(_orbitAngle);
        var rel = pos - _base;
        double height = Dot(rel, _up);
        var flat = rel - _up * height;

        // A player close by: stop and hold position so they can dock, board and trade. The visit
        // clock pauses meanwhile, so the trader never leaves while someone is alongside it.
        bool hold = PlayerNear && Phase is TraderPhase.Approaching or TraderPhase.Visiting;
        if (hold != Holding)
        {
            Holding = hold;
            Trace(hold ? "Player alongside: holding position." : "Player gone: resuming.");
            if (hold && !_holdAnnounced)
            {
                _holdAnnounced = true;
                Say(Pick(Cfg.HoldLines));
            }
        }
        if (hold)
        {
            // Pause the visit clock only up to MaxHoldExtraSeconds in total, so a player who stays
            // nearby (e.g. working at a base inside the range) doesn't keep the trader forever.
            if (Phase == TraderPhase.Visiting && _holdTime < Cfg.MaxHoldExtraSeconds)
                _visitEnd += dt;
            // Time spent holding for a player doesn't count toward the approach timeout.
            if (Phase == TraderPhase.Approaching)
                _phaseStart += dt;
            _holdTime += dt;
            if (Phase == TraderPhase.Visiting)
            {
                if (!_reminded && _visitEnd - Now < Cfg.LastCallSeconds)
                {
                    _reminded = true;
                    Say(Pick(Cfg.ReminderLines));
                }
                if (Now >= _visitEnd)
                {
                    StartLeaving(Pick(Cfg.DepartureLines), TraderPhase.Leaving);
                    return true;
                }
            }
            forward = default; // keep the current heading (only level the roof)
            return true;       // velocity zero: the ship stops where it is
        }

        switch (Phase)
        {
            case TraderPhase.Approaching:
            {
                // Head for the nearest point of the orbit circle.
                var dirFlat = Len(flat) > 1 ? Norm(flat) : Horizontal(_orbitAngle);
                var target = _base + dirFlat * OrbitR + _up * Cfg.OrbitAltitude;
                var to = target - pos;
                double d = Len(to);
                velocity = Norm(to) * Math.Min(Cfg.CruiseSpeed, Math.Max(3, d * 0.25));
                velocity = Avoid(pos, velocity, Cfg.CruiseSpeed);
                forward = velocity;
                // Arrived - or obstacles keep it from the exact orbit point: after a while, start
                // circling from wherever it is rather than approaching forever.
                bool stuck = Now - _phaseStart > Cfg.ApproachTimeoutSeconds;
                if (stuck)
                    Trace($"Approach took over {Cfg.ApproachTimeoutSeconds:0} s ({d:0} m short); circling from here.");
                if (d < 40 || stuck)
                {
                    _orbitAngle = Math.Atan2(Dot(dirFlat, _north), Dot(dirFlat, _east));
                    _visitEnd = Now + Lerp(Cfg.MinVisitSeconds, Cfg.MaxVisitSeconds, _rng.NextDouble());
                    _reminded = false;
                    SetPhase(TraderPhase.Visiting);
                    Say(Pick(Cfg.ArrivalLines));
                }
                return true;
            }
            case TraderPhase.Visiting:
            {
                double r = OrbitR;
                _orbitAngle += _orbitDir * Cfg.OrbitSpeed / r * dt;
                var target = _base + Horizontal(_orbitAngle) * r + _up * Cfg.OrbitAltitude;
                var tangent = Norm(Cross(_up, Horizontal(_orbitAngle))) * _orbitDir;
                // Feed-forward along the circle plus a correction toward the moving target point.
                velocity = tangent * Cfg.OrbitSpeed + (target - pos) * 0.3;
                velocity = Avoid(pos, Clamp(velocity, Cfg.CruiseSpeed), Cfg.CruiseSpeed);
                forward = tangent;
                if (!_reminded && _visitEnd - Now < Cfg.LastCallSeconds)
                {
                    _reminded = true;
                    Say(Pick(Cfg.ReminderLines));
                }
                if (Now >= _visitEnd)
                    StartLeaving(Pick(Cfg.DepartureLines), TraderPhase.Leaving);
                return true;
            }
            case TraderPhase.Leaving:
            case TraderPhase.Fleeing:
            {
                double speed = Phase == TraderPhase.Fleeing ? Cfg.FleeSpeed : Cfg.CruiseSpeed;
                double ramp = Math.Min(1, 0.2 + (Now - _phaseStart) / 8);
                velocity = Avoid(pos, _exitDir * speed * ramp, speed);
                forward = velocity;
                return Len(rel) < Cfg.DespawnDistance;
            }
            default:
                return true;
        }
    }

    private void StartLeaving(string line, TraderPhase phase)
    {
        // Away from the base: outward along the current orbit bearing, climbing.
        _exitDir = Norm(Horizontal(_orbitAngle) + _up * 0.35);
        SetPhase(phase);
        Say(line);
    }

    private void SetPhase(TraderPhase p)
    {
        if (p == TraderPhase.Approaching)
        {
            SpawnTime = Now;
            _holdAnnounced = false;
            _holdTime = 0;
        }
        if (p is TraderPhase.Leaving or TraderPhase.Fleeing or TraderPhase.Idle)
            Holding = false;
        Trace($"Phase {Phase} -> {p}");
        Phase = p;
        _phaseStart = Now;
    }

    private void ScheduleNext()
    {
        double mins = Lerp(Cfg.MinMinutesBetweenVisits, Cfg.MaxMinutesBetweenVisits, _rng.NextDouble());
        _nextVisitAt = Now + mins * 60;
        Trace($"Next visit in {mins:0.0} min.");
    }

    public string Pick(string[]? lines) => lines == null || lines.Length == 0 ? "" : lines[_rng.Next(lines.Length)] ?? "";

    private Vector3D Horizontal(double a) => _east * Math.Cos(a) + _north * Math.Sin(a);

    // Small vector helpers (kept local so the logic doesn't depend on math API details).
    public static double Dot(Vector3D a, Vector3D b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vector3D Cross(Vector3D a, Vector3D b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static double Len(Vector3D a) => Math.Sqrt(Dot(a, a));
    public static Vector3D Norm(Vector3D a) { double l = Len(a); return l < 1e-9 ? new Vector3D(0, 0, 0) : a * (1 / l); }
    public static Vector3D Clamp(Vector3D v, double max) { double l = Len(v); return l > max ? v * (max / l) : v; }
    private static double Lerp(double a, double b, double t) => a + (Math.Max(a, b) - a) * t;
}
