using System.Text.Json;
using SE2Core;

namespace SE2WanderingTrader;

/// <summary>
/// Tuning, hot-reloaded from WanderingTrader.json next to the deployed DLL (created with defaults
/// on first run). Edit and save while the game runs; changes apply within a second.
/// </summary>
public sealed class TraderConfig
{
    public bool Enabled { get; set; } = true;
    public string BlueprintName { get; set; } = "Trade Ship";
    /// <summary>
    /// Several trader ships: each visit picks one at random, e.g. ["Trade Ship 1", "Trade Ship 2", "Trade Ship 3"].
    /// When empty, BlueprintName is used. Each needs a Trade Terminal block.
    /// </summary>
    public string[] BlueprintNames { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Also use every saved blueprint whose name starts with this (e.g. "Trade Ship 2", "Trade Ship 3 1").
    /// Empty = only the names listed above.
    /// </summary>
    public string BlueprintPrefix { get; set; } = "Trade Ship";

    private static readonly string BlueprintsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "AppData", "Blueprints");
    private static (DateTime Stamp, string[] Names) _folderCache;

    /// <summary>
    /// The blueprint names in use: BlueprintNames (or BlueprintName if that list is empty), plus every
    /// blueprint folder starting with BlueprintPrefix. Only names that exist on disk are kept when any do.
    /// </summary>
    public List<string> AllBlueprintNames()
    {
        var list = (BlueprintNames ?? Array.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
        if (list.Count == 0 && !string.IsNullOrWhiteSpace(BlueprintName))
            list.Add(BlueprintName.Trim());

        var onDisk = SavedBlueprints();
        if (!string.IsNullOrWhiteSpace(BlueprintPrefix))
            list.AddRange(onDisk.Where(n => n.StartsWith(BlueprintPrefix.Trim(), StringComparison.OrdinalIgnoreCase)));

        var distinct = list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Drop listed names that aren't saved (when we can see the folder), so they don't spam the log.
        if (onDisk.Length > 0)
        {
            var existing = distinct.Where(n => onDisk.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            if (existing.Count > 0) distinct = existing;
        }
        distinct.Sort(StringComparer.OrdinalIgnoreCase);
        return distinct;
    }

    /// <summary>Blueprint folder names, re-read when the folder changes.</summary>
    private static string[] SavedBlueprints()
    {
        try
        {
            if (!Directory.Exists(BlueprintsDir)) return Array.Empty<string>();
            var stamp = Directory.GetLastWriteTimeUtc(BlueprintsDir);
            if (stamp != _folderCache.Stamp || _folderCache.Names == null)
                _folderCache = (stamp, Directory.GetDirectories(BlueprintsDir).Select(Path.GetFileName).OfType<string>().ToArray());
            return _folderCache.Names;
        }
        catch { return Array.Empty<string>(); }
    }

    // Scheduling (minutes of real play time).
    public double FirstVisitMinutes { get; set; } = 2;
    public double MinMinutesBetweenVisits { get; set; } = 15;
    public double MaxMinutesBetweenVisits { get; set; } = 25;
    public double MinVisitSeconds { get; set; } = 180;
    public double MaxVisitSeconds { get; set; } = 300;
    /// <summary>The "departing soon" warning comes this many seconds before the trader leaves.</summary>
    public double LastCallSeconds { get; set; } = 60;

    // Flight (metres, m/s). "Up" is away from gravity, or the base grid's up in space.
    public double SpawnDistance { get; set; } = 2500;
    public double SpawnAltitude { get; set; } = 400;
    public double OrbitRadius { get; set; } = 250;
    public double OrbitAltitude { get; set; } = 150;
    public double CruiseSpeed { get; set; } = 60;
    public double OrbitSpeed { get; set; } = 15;
    public double FleeSpeed { get; set; } = 120;
    public double DespawnDistance { get; set; } = 3000;
    public double TurnRate { get; set; } = 0.6;
    /// <summary>Which grid axis is the ship's nose: "-Z" (SE default), "+Z", "+X", "-X".</summary>
    public string ForwardAxis { get; set; } = "-Z";
    /// <summary>If the trader hasn't reached its circling point after this long (obstacles in the way), it starts circling anyway.</summary>
    public double ApproachTimeoutSeconds { get; set; } = 150;
    /// <summary>Extra gap (m) kept between the trader's hull and asteroids/stations.</summary>
    public double AvoidMargin { get; set; } = 40;
    /// <summary>How far ahead (seconds at current speed) the trader looks for obstacles.</summary>
    public double AvoidLookAheadSeconds { get; set; } = 8;
    /// <summary>A player (on foot or in a ship) this close to the trader makes it stop and hold position. 0 = off.</summary>
    public double PlayerHoldDistance { get; set; } = 200;
    /// <summary>
    /// A visit to a base this far (m) or more from every player is "remote": the player gets one
    /// RemoteVisitLines notice naming the place, and the trader's other lines stay out of earshot
    /// until a player comes within this distance of the ship.
    /// </summary>
    public double FarVisitDistance { get; set; } = 10000;
    /// <summary>While a player is near, the visit clock pauses - but by at most this many seconds per visit in total.</summary>
    public double MaxHoldExtraSeconds { get; set; } = 300;

    // Trading.
    public int MinTraderCredits { get; set; } = 20000;
    public int MaxTraderCredits { get; set; } = 60000;
    public int MinOres { get; set; } = 3;
    public int MaxOres { get; set; } = 5;
    public int MinParts { get; set; } = 3;
    public int MaxParts { get; set; } = 6;
    public int MinConsumables { get; set; } = 2;
    public int MaxConsumables { get; set; } = 4;
    public int DefaultStock { get; set; } = 50;

    // Hostility: damage below this (block HP) is ignored, and none counts in the first seconds after spawning.
    public double MinDamageToFlee { get; set; } = 1;
    public double DamageGraceSeconds { get; set; } = 10;

    public string[] ArrivalLines { get; set; } =
    {
        "Greetings, friend! Picked up your signal. Got wares and credits aplenty - come take a look.",
        "Ahoy there! Wandering Trader, open for business. Ores, parts, supplies - and I'm buying too.",
        "Your beacon's a welcome sight. I'll circle a few minutes - visit my trade terminal!",
    };
    /// <summary>{place} = "near Verdure" or similar, {base} = the grid it is visiting, {km} = distance from you.</summary>
    public string[] RemoteVisitLines { get; set; } =
    {
        "Trader signal: a Wandering Trader is approaching {base} {place} ({km} km from you).",
        "Long-range comms: Wandering Trader inbound to {base} {place}, {km} km out. Head over to trade!",
        "A Wandering Trader has picked up the signal from {base} {place} - {km} km away.",
    };
    public string[] HoldLines { get; set; } =
    {
        "Holding position - come aboard, the terminal's open!",
        "All stop. Dock up or walk on over, friend.",
        "I'll hold here while you browse.",
    };
    public string[] ReminderLines { get; set; } =
    {
        "Departing in 60 seconds - last call on deals!",
        "One minute till I burn out of here. Last chance to trade, friend!",
        "Sixty seconds and I'm gone - grab what you need now!",
    };
    public string[] DepartureLines { get; set; } =
    {
        "Pleasure doing business. Safe skies, engineer!",
        "Off to the next signal. Keep that beacon lit for me!",
        "Cargo's lighter, wallet's heavier. Until next time!",
        "The void calls. Fair winds and full tanks!",
        "That's me packed up. Keep your welders hot and your reactors cool!",
        "Business is done here. Look for my lights on the horizon next time.",
        "Thanks for the trade, engineer. May your hulls hold and your drills run true.",
        "Plotting a course for the next signal. Don't spend it all at once!",
        "Time to move on - other engineers need parts too. Until we meet again!",
        "Hatches sealed, engines warm. Safe building, friend!",
    };
    public string[] FleeLines { get; set; } =
    {
        "Hostiles! I'm out of here - no deals for you!",
        "Shooting at a trader? Remember this next time you need parts!",
        "Under fire! Burning for the horizon!",
        "That's how you treat guests? Prices just went up for you, engineer!",
        "Taking fire! All power to engines - I'm gone!",
        "You'll regret that. Word travels fast among traders!",
        "Weapons hot? Then my terminal's closed. Goodbye!",
        "Mayday, mayday - hostile engineer! Burning out now!",
        "I came to trade, not to fight. Find another supplier!",
    };

    // ---- loading ----
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static string? _path;
    private static DateTime _stamp;
    public static TraderConfig Current { get; private set; } = new();

    /// <summary>Call ~1 Hz from any thread. Creates the file with defaults if missing.</summary>
    public static void Poll()
    {
        try
        {
            _path ??= Path.Combine(Path.GetDirectoryName(typeof(TraderConfig).Assembly.Location) ?? ".", "WanderingTrader.json");
            if (!File.Exists(_path))
            {
                File.WriteAllText(_path, JsonSerializer.Serialize(new TraderConfig(), JsonOpts));
                Log.Write($"Wrote default config: {_path}");
            }
            var stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp == _stamp)
                return;
            _stamp = stamp;
            Current = JsonSerializer.Deserialize<TraderConfig>(File.ReadAllText(_path), JsonOpts) ?? new TraderConfig();
            Log.Write($"Config loaded (Enabled={Current.Enabled}, blueprints {string.Join(", ", Current.AllBlueprintNames().Select(n => $"\"{n}\""))}).");
        }
        catch (Exception ex)
        {
            Log.Write($"Config error (keeping previous values): {ex.Message}");
        }
    }
}
