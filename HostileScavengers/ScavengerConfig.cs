using System.Text.Json;
using SE2Core;

namespace SE2HostileScavengers;

/// <summary>
/// Tuning, hot-reloaded from HostileScavengers.json next to the deployed DLL (created with defaults
/// on first run). Edit and save while the game runs; changes apply within a second.
/// </summary>
public sealed class CrewTier
{
    public int MaxCrew { get; set; }
    public string Name { get; set; } = "";
    public int Riflemen { get; set; }
    /// <summary>Each grinder heads back to the ship (with a "can't carry any more" line) after grinding this many blocks.</summary>
    public int BlocksEach { get; set; } = 25;
}

public sealed class ScavengerConfig
{
    /// <summary>The tier for a crew of this size (the last tier if it is bigger than all of them).</summary>
    public CrewTier TierFor(int crew)
    {
        var tiers = (Tiers ?? Array.Empty<CrewTier>()).Where(t => t != null).OrderBy(t => t.MaxCrew).ToList();
        foreach (var t in tiers)
            if (crew <= t.MaxCrew) return t;
        return tiers.LastOrDefault() ?? new CrewTier { MaxCrew = int.MaxValue, Name = ShipName, Riflemen = 0 };
    }

    /// <summary>false = no new raids (manual summon too). A raid already under way plays out.</summary>
    public bool Enabled { get; set; } = true;

    // ---- the ship ----
    /// <summary>
    /// Ship templates; each raid picks one at random. The game's own cargo/patrol encounter ships:
    /// "ArmedRenegadePathfinder", "ArmedGladius", "ArmedCentreLineH2", "ArmedCentreLineC",
    /// "UnarmedPathfinder", "UnarmedNova35" - and/or your own saved blueprints as "bp:" + name
    /// (e.g. "bp:Aquila" after saving an Aquila as a blueprint). Templates that fail to load are skipped.
    /// </summary>
    public string[] ShipTemplates { get; set; } =
    {
        "ArmedRenegadePathfinder",
        "ArmedGladius",
        "ArmedCentreLineH2",
    };
    /// <summary>NPC character prefab (the game's generic NPC).</summary>
    public string NpcPrefabGuid { get; set; } = "38df3352-aaa4-47a0-a6a6-38b42af72aac";
    /// <summary>
    /// Tool the crew holds: a hand grinder TOOL server prefab (GrinderMkN_Server) - Mk1 efacf7cd-db36-4176-a899-7ec973733a51,
    /// Mk2 2a4b6f0b-c2c0-4afe-99e9-6687ae6e9b97, Mk3 3b17f1b2-85c4-4f03-b2da-ae6a20cb9b07, Mk4 2b14c152-0fc7-4184-a862-d8aa0672de46.
    /// Not the grinder ITEM prefab: that has no ToolComponent (nothing in hand, and the game crashes when the NPC dies).
    /// </summary>
    public string GrinderPrefabGuid { get; set; } = "2a4b6f0b-c2c0-4afe-99e9-6687ae6e9b97";

    /// <summary>Grinder item server prefabs (wrong, from older configs) -> their tool server prefabs.</summary>
    private static readonly Dictionary<string, string> ItemToTool = new()
    {
        ["89b06df2-5a94-4ad9-a083-48e1df46edc2"] = "efacf7cd-db36-4176-a899-7ec973733a51",
        ["02a10b3c-1a58-4e85-94db-66fae83402c7"] = "2a4b6f0b-c2c0-4afe-99e9-6687ae6e9b97",
        ["440a5592-113d-4c22-8d99-1520469c99fb"] = "3b17f1b2-85c4-4f03-b2da-ae6a20cb9b07",
        ["61dab28b-4f8c-4665-a0dd-d246a967af29"] = "2b14c152-0fc7-4184-a862-d8aa0672de46",
    };

    public static string ToolPrefabFor(string guid)
    {
        var g = (guid ?? "").Trim().ToLowerInvariant();
        return ItemToTool.TryGetValue(g, out var tool) ? tool : g;
    }
    /// <summary>HUD name used only if Tiers is empty (normally the tier's Name is used). Empty = keep the template's name.</summary>
    public string ShipName { get; set; } = "Raider Scavengers";
    /// <summary>HUD marker colour for the ship, "R,G,B" 0-255. Empty = the game's colour.</summary>
    public string MarkerColor { get; set; } = "230,40,30";
    /// <summary>Remove the ship's turrets and guns when it spawns, so it can't shoot. true = harmless ship.</summary>
    public bool DisarmShip { get; set; } = true;
    /// <summary>Fallback nose axis for a ship with no seat ("-Z", "+Z", "+X", "-X"); normally the nose is read from the cockpit/control seat.</summary>
    public string ForwardAxis { get; set; } = "-Z";

    // ---- scheduling (minutes of real play time while a world is loaded) ----
    /// <summary>Raids never come more often than this. 60 = at most once per hour.</summary>
    public double MinMinutesBetweenRaids { get; set; } = 60;
    public double MaxMinutesBetweenRaids { get; set; } = 90;
    /// <summary>First automatic raid this long after loading a world (never sooner than MinMinutesBetweenRaids would allow).</summary>
    public double FirstRaidMinutes { get; set; } = 60;

    // ---- flight (metres, m/s) ----
    public double SpawnDistance { get; set; } = 10000;
    /// <summary>Extra height above the base on spawn (planets: keeps the approach clear of terrain).</summary>
    public double SpawnAltitude { get; set; } = 400;
    /// <summary>The ship holds this high above the base's centre while the crew raids (planets).</summary>
    public double HoldAltitude { get; set; } = 40;
    /// <summary>Each raid parks at a random height between HoldAltitude and this (m above the base centre).</summary>
    public double HoldAltitudeMax { get; set; } = 80;
    public double CruiseSpeed { get; set; } = 90;
    public double FinalApproachSpeed { get; set; } = 25;
    public double FleeSpeed { get; set; } = 110;
    /// <summary>The ship stops this far from the edge of the base (all its grids) and the crew disembarks.</summary>
    public double DeployDistance { get; set; } = 150;
    /// <summary>Each raid parks at a random straight-line distance between DeployDistance and this (m off the base edge, height included). Same as DeployDistance = always that distance.</summary>
    public double DeployDistanceMax { get; set; } = 150;
    public double AvoidMargin { get; set; } = 60;
    public double AvoidLookAheadSeconds { get; set; } = 8;
    public double TurnRate { get; set; } = 1.2;
    /// <summary>Give up on the exact stop point after this long and deploy from where it is.</summary>
    public double ApproachTimeoutSeconds { get; set; } = 420;
    /// <summary>If the ship is within StallDeployDistance of the base and gets no closer for StallSeconds, the crew deploys from there.</summary>
    public double StallDeployDistance { get; set; } = 600;
    public double StallSeconds { get; set; } = 15;
    /// <summary>A dismissed ship (Numpad3) is removed once this far from the base (m).</summary>
    public double DespawnDistance { get; set; } = 12000;
    /// <summary>A ship that was repelled or got away with its loot is removed only this far out (m): time to hunt it down.</summary>
    public double EscapeDespawnDistance { get; set; } = 30000;

    // ---- crew ----
    /// <summary>Crew size is picked at random in this range when the ship spawns; it sets the tier (see Tiers).</summary>
    public int MinCrew { get; set; } = 1;
    public int MaxCrew { get; set; } = 10;
    /// <summary>
    /// Crew-size tiers, smallest first: a crew of up to MaxCrew uses that tier's Name (the ship's HUD name,
    /// followed by a random ID like "KX-47") and puts out that many Riflemen (armed with rifles, they fight the player).
    /// </summary>
    public CrewTier[] Tiers { get; set; } =
    {
        new() { MaxCrew = 3, Name = "Rookie Scavengers", Riflemen = 0, BlocksEach = 10 },
        new() { MaxCrew = 5, Name = "Skilled Scavengers", Riflemen = 1, BlocksEach = 25 },
        new() { MaxCrew = 10, Name = "Elite Scavengers", Riflemen = 2, BlocksEach = 50 },
    };
    /// <summary>Add a random "AB-12" ID after the ship's HUD name.</summary>
    public bool ShipId { get; set; } = true;
    /// <summary>Rifle TOOL server prefab (Rifle_Server).</summary>
    public string RiflePrefabGuid { get; set; } = "eb2e3c27-2542-4274-adfc-a1c82dab9b47";
    /// <summary>Rifle magazine item, given to each rifleman (they need ammo; dropped in their backpack).</summary>
    public string RifleMagazineGuid { get; set; } = "64ceb520-d2f0-433f-88fa-5ddc900b5f60";
    public int RifleMagazines { get; set; } = 6;
    /// <summary>The game's combat behaviour tree riflemen get once they land by the base (StaticGuard: holds the spot, fights players it sees).</summary>
    public string RiflemanTreeGuid { get; set; } = "790f3c85-b5c6-4836-a675-d9a9bbb1d402";
    /// <summary>Riflemen land this far outside the base's edge (m).</summary>
    public double RiflemanPostDistance { get; set; } = 12;
    /// <summary>Grinders go for a door they can see within this range (m) before anything else.</summary>
    public double DoorSightRange { get; set; } = 80;
    /// <summary>Raid is repelled once this fraction of the boarding crew is dead.</summary>
    public double RepelKillFraction { get; set; } = 0.8;
    /// <summary>Raid is repelled once the ship has lost this fraction of its blocks' integrity (base defences or players).</summary>
    public double RepelShipDamageFraction { get; set; } = 0.25;
    /// <summary>No damage counts for this long after spawning (spawn bumps).</summary>
    public double DamageGraceSeconds { get; set; } = 10;
    /// <summary>Crew movement speed (jetpack / walk), m/s.</summary>
    public double CrewSpeed { get; set; } = 6;
    /// <summary>A crew member grinds a block from this close (m).</summary>
    public double GrindReach { get; set; } = 3;
    /// <summary>Build progress each crew member removes per second (0..1 of a block). 0.08 = ~12 s per block.</summary>
    public double GrindRatePerSecond { get; set; } = 0.08;
    /// <summary>After this long raiding the crew leaves with what it has (not repelled).</summary>
    public double MaxRaidMinutes { get; set; } = 12;
    /// <summary>Seconds the survivors get to fly back aboard before the ship leaves.</summary>
    public double RecallSeconds { get; set; } = 20;
    /// <summary>Put an NPC pilot in the ship's cockpit/control seat.</summary>
    public bool SeatPilot { get; set; } = true;

    // ---- loot dropped by a killed crew member (besides what it ground off your base) ----
    public int MinRandomLootStacks { get; set; } = 1;
    public int MaxRandomLootStacks { get; set; } = 3;

    // ---- lines ----
    /// <summary>Title of the plugin's own notices ("No player base found", "dismissed").</summary>
    public string Title { get; set; } = "HostileScavengersPlugin";
    /// <summary>Who speaks the arrival, 5 km / 1 km taunts, deploy and parting lines.</summary>
    public string LeaderTitle { get; set; } = "Scavenger Leader";
    /// <summary>Who speaks the repelled, "pockets full" and haul lines.</summary>
    public string CrewTitle { get; set; } = "Scavenger";
    /// <summary>The leader's parting line (BeatenLines or GotAwayLines) comes once the leaving ship is this far out (m).</summary>
    public double DepartureLineDistance { get; set; } = 5000;
    /// <summary>Parting line after being repelled.</summary>
    public string[] BeatenLines { get; set; } =
    {
        "We'll be back - and next time we're bringing friends!",
        "Enjoy it while it lasts. We know where you live now.",
        "Lucky shots, that's all it was. We'll be back for the rest.",
        "Fine, you win this round. There's always another round.",
        "Mark my words: next time we bring a bigger ship.",
        "You haven't seen the last of us. Not even close.",
        "Keep your scrap. We'll take it off your corpse next time.",
        "Somebody owes me a crew. And somebody is going to pay.",
        "Laugh it up. Every scavenger in the sector will hear about this base.",
        "That's twice the bounty on your head now. We'll be back to collect.",
    };
    /// <summary>Parting line after getting away with their haul.</summary>
    public string[] GotAwayLines { get; set; } =
    {
        "That was great - they didn't stand a chance! Did you get anything good?",
        "Easiest job all week. What's in the bags, crew?",
        "Ha! Not a shot fired. Somebody tell me we got the good stuff.",
        "In and out, pockets full. I love this job.",
        "They'll be scratching their heads for days. Count it up, boys!",
        "Told you it was easy pickings. Who's buying drinks?",
        "Barely broke a sweat. Same time next week?",
        "Nobody even came out to say goodbye. Rude. Anyway - what did we get?",
        "Smooth as you like. Let's see what we pulled off that rig.",
        "Another satisfied customer! Bag count, everyone - let's hear it.",
    };
    /// <summary>Shown when a raid starts.</summary>
    public string[] ArrivalLines { get; set; } =
    {
        "Found a base that looks like easy pickings. Grinders out, crew!",
        "Scanner says this outpost is soft. Easy pickings - let's strip it bare.",
        "Look at that, nobody watching. Easy pickings - bring the big bags.",
        "Engineer's base on the scope. Looks like easy pickings to me.",
        "Fresh salvage, barely defended. Easy pickings! Moving in.",
        "Somebody built us a present out here. Let's go unwrap it.",
        "Found a nest of shiny parts. Easy pickings, if we're quick about it.",
        "That base won't miss a few plates. Easy pickings, lads.",
        "Ten klicks out and closing. Target looks like easy pickings.",
        "Smells like free components. Easy pickings - grinders hot!",
    };
    /// <summary>Shown when the crew is repelled (80% killed or the ship badly damaged).</summary>
    public string[] RepelledLines { get; set; } =
    {
        "Too dangerous! We're out of here!",
        "This one bites back - abort, abort! Everyone back to the ship!",
        "Not worth dying over scrap. We're leaving!",
        "They've got teeth! Pull out, pull out!",
        "Bad intel, crew - this is no soft target. Burn for the exit!",
        "Forget the loot, save your hides! We're gone!",
        "Easy pickings, my thruster. Retreat!",
        "We're taking too much heat - disengage and run!",
        "Fine, keep your junk! We're out of here!",
        "Mark this base hostile and never come back. Retreating!",
    };
    /// <summary>Shown once when the ship comes within CloseInDistance of the base.</summary>
    public double CloseInDistance { get; set; } = 5000;
    public string[] CloseInLines { get; set; } =
    {
        "Do you think they even see us coming?",
        "Five klicks out and not a peep from them. Do they even see us coming?",
        "No hail, no warning shots... I don't think they see us coming.",
        "Keep it quiet, crew. Bet they don't even see us coming.",
        "Still nothing on their comms. Do you think anyone's even home?",
    };
    /// <summary>Shown once when the ship comes within FinalApproachDistance of the base.</summary>
    public double FinalApproachDistance { get; set; } = 1000;
    public string[] FinalApproachLines { get; set; } =
    {
        "Oh, this is going to be fun.",
        "One klick out. Oh, this is going to be fun!",
        "Grinders up, smiles on. This is going to be fun.",
    };
    /// <summary>Shown when the crew disembarks.</summary>
    public string[] DeployLines { get; set; } =
    {
        "Hatches open - go, go, go! Grind anything that isn't nailed down.",
        "Boarding party out. Strip what you can carry.",
        "Everybody out! Grinders on, eyes open.",
    };
    /// <summary>Said by a grinder that has reached its tier's BlocksEach and heads back to the ship.</summary>
    public string[] FullLines { get; set; } =
    {
        "I've got all I can carry - headed back to the ship!",
        "Bags are bursting! I'm heading back.",
        "That's my share. Back to the ship!",
        "Can't fit another plate in here. Heading home!",
        "Loaded up! Somebody cover me, I'm going back.",
    };
    /// <summary>Shown when the raid runs out of time and they leave with their haul (not repelled).</summary>
    public string[] HaulLines { get; set; } =
    {
        "Bags are full. Back to the ship, we're done here.",
        "Good haul! Recall the crew, let's not push our luck.",
        "That'll do. Everyone aboard - we're leaving.",
    };

    // ---- loading ----
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static string? _path;
    private static DateTime _stamp;
    public static ScavengerConfig Current { get; private set; } = new();

    /// <summary>Call ~1 Hz from any thread. Creates the file with defaults if missing.</summary>
    public static void Poll()
    {
        try
        {
            _path ??= Path.Combine(Path.GetDirectoryName(typeof(ScavengerConfig).Assembly.Location) ?? ".", "HostileScavengers.json");
            if (!File.Exists(_path))
            {
                File.WriteAllText(_path, JsonSerializer.Serialize(new ScavengerConfig(), JsonOpts));
                Log.Write($"Wrote default config: {_path}");
            }
            var stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp == _stamp)
                return;
            _stamp = stamp;
            Current = JsonSerializer.Deserialize<ScavengerConfig>(File.ReadAllText(_path), JsonOpts) ?? new ScavengerConfig();
            Log.Write($"Config loaded (Enabled={Current.Enabled}, templates {string.Join(", ", Current.ShipTemplates)}).");
        }
        catch (Exception ex)
        {
            Log.Write($"Config error (keeping previous values): {ex.Message}");
        }
    }
}
