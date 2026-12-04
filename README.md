# SE2MergedProjects

Space Engineers 2 prototype plugin that bundles all current prototypes into one DLL:

| Prototype | Version | In one line |
|---|---|---|
| **Hostile Scavengers** | 0.1.0 | At most once an hour a hostile scavenger ship raids your base with a crew of grinders. |
| **Loot All** | 0.2.0 | Empty a container or backpack into your inventory in one click, or with Shift+F. |
| **Wandering Trader** | 0.1.0 | A trade ship visits your antenna, circles with wares and credits, then leaves. |

Load `SE2MergedProjects.dll` and you get all three. Each one keeps its own features, settings file and
on/off switch, and if a game update breaks one of them, the other two keep working.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it (in a COPY of your world)

1. Unzip anywhere.
2. Make a test copy of a world: in File Explorer open `%APPDATA%\SpaceEngineers2\AppData\SaveGames`,
   copy your world's folder and paste it back, or load the world and use **Save As**. The scavengers
   really grind blocks off your base, so never test in the original.
3. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
   Prefer Steam? Add `-plugins:"C:\full\path\to\SE2MergedProjects.dll"` to the game's Launch Options.
4. Load the **copy**. You need a grid you own (the biggest is "your base"), with an **antenna** for the trader.
5. Then:
   - **Raid:** press **Numpad1** to call one now, **Numpad3** to send it away.
   - **Trader:** needs a blueprint named **Trade Ship** containing a **Trade Terminal**
     (in `%APPDATA%\SpaceEngineers2\AppData\Blueprints`). Press **Numpad7** to summon it now, **Numpad8** to send it away.
   - **Loot:** open a container or backpack (F) and click the arrow buttons between the two panels,
     or look at it and press **Shift+F**.

## Keys

| Default | What it does | Id |
|---|---|---|
| Numpad1 | Start a scavenger raid now | `scavSummon` |
| Numpad3 | Send the current raid away | `scavDismiss` |
| Numpad7 | Summon the trader now (if none is visiting) | `traderSummon` |
| Numpad8 | Send the visiting trader away | `traderDismiss` |
| Shift (+ the game's Use key, F) | Loot the highlighted container/backpack | `lootModifier` |

To rebind, create `keys.json` next to `SE2MergedProjects.dll`, e.g.
`{"scavSummon": "Keyboard::F6", "traderSummon": "Keyboard::F7"}`.
The ids changed from the standalone plugins (`summon`/`dismiss` were shared by two of them), so a
`keys.json` from those needs the new names.

## Hostile Scavengers

At most once an hour (60-90 minutes apart, first 60 minutes after loading) a hostile scavenger ship
appears 10 km out, announces it has found "easy pickings", flies to your base and puts out a crew of
1-10 NPCs with grinders who strip your blocks. Bigger crews bring riflemen. Kill 80% of the crew or
knock 25% off their ship with weapons and they flee. Killed scavengers drop backpacks with the parts
they stole plus some random items.

- The ship is one of the game's own cargo/patrol ships, owned by the hostile NPC faction and disarmed
  by default (`"DisarmShip": false` keeps its guns). Its red HUD marker shows the crew tier and an ID.
- Crew size sets the tier: 1-3 **Rookie** (10 blocks each), 4-5 **Skilled** (one rifleman, 25 blocks each),
  6-10 **Elite** (two riflemen, 50 blocks each). A full grinder flies back aboard; when all are full or
  dead the ship leaves. After 12 minutes it leaves anyway.
- Grinders work from the outside in, door first if they can see one, and never pass through blocks.
  Riflemen use the game's own combat AI.
- A repelled or successful ship flies until it is 30 km out, so you can chase it. A dismissed one vanishes at 12 km.
- To watch the crew deploy without a fight, switch your turrets off first: they otherwise knock 25%
  off the ship at about 2.5 km and it flees before it arrives.
- Settings: `HostileScavengers.json` next to the DLL (timings, distances, crew, thresholds, loot,
  ships, all lines). `ShipTemplates` takes the game's ships by name or your own blueprints as `"bp:<name>"`.
  `"Enabled": false` stops new raids.

## Loot All

- **Two buttons between the inventory panels**, in the gap the game already leaves there:
  - **Loot all** (tall, left arrow): moves every stack from the container/backpack you opened, plus
    every connected inventory the right panel shows, into your character's inventories. Follows the
    right panel's filters.
  - **Deposit all** (right arrow): the reverse, into the container first, then connected inventories.
- **Shift+F** while looking at a container or backpack loots it without opening the screen.
- Items move through the game's own transfer, so capacity, filters and access rules still apply.
  Results show as a game notice.

## Wandering Trader

- Every 15-25 minutes (first visit after 2) the trader picks one of your grids with an antenna and
  spawns your "Trade Ship" blueprint ~2.5 km out, owned by the game's neutral NPC identity.
  `BlueprintNames` in `WanderingTrader.json` takes several (one is picked at random per visit).
- Its Trade Terminal gets random ores, parts and consumables plus 20,000-60,000 credits to buy from you.
- It circles at ~250 m for 3-5 minutes, warns 60 s before leaving, then leaves. Come within 200 m and
  it holds position so you can board and trade (up to 5 extra minutes).
- Weapon hits (after a 10 s grace period) make it flee. Collisions don't count.
- Settings: `WanderingTrader.json` next to the DLL. `"Enabled": false` stops new visits.

## Playing them together

- A raid and a trader visit can happen at the same time. Raids and visits only target grids you own,
  so the scavengers never raid the trader and the trader never visits the scavengers. Your own
  turrets may still shoot the scavenger ship near the trader, and the trader flees if it is hit.
- Loot All works on the scavengers' death backpacks: Shift+F on a backpack picks it up in one go.

## Turning it off

- **For good:** start the game normally from Steam, without `launch.cmd`/`run-game.ps1`, and remove the
  `-plugins:` Launch Option if you added one. Nothing in the game files is changed.
- **One prototype while playing:** set `"Enabled": false` in `HostileScavengers.json` or `WanderingTrader.json`.
  Numpad3 / Numpad8 send away a raid or trader already under way.

## Known limits

- Prototype: single player only.
- SE2 4.0 has no chat, so the scavengers' and trader's lines are HUD notifications.
- Scavenger grinders are moved by the plugin, not the game's NPC AI, so they don't take cover; grinder
  sparks/sound may not show. Riflemen walk, so on a base in open space they may just stand and shoot.
- The trader has no NPC pilot; obstacles are treated as spheres and planet terrain is not avoided.
  In survival its armour may look unfinished on screen for a few seconds. Grinding it may not count as an attack.
- Loot All on a big ship's conveyor network takes everything connected (fuel, ice, ammo). Shift+F only
  loots the one container/backpack, skips the rare-loot fanfare, and may do nothing on production blocks.
- Saving mid-raid keeps the scavenger ship and crew as ordinary hostile grids/NPCs. Saving during a
  trader visit removes the trader on the next load.
- With the plugin loaded, the game's crash reporter fires on exit because it flags Harmony. It's harmless.
- Built against Space Engineers 2 4.0.0.3169 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\MergedProjects\` (one log for all three; each feature logs an ON/OFF line at start)
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Don't load the standalone plugins as well

Loading this together with `SE2HostileScavengers.dll`, `SE2LootAll.dll` or `SE2WanderingTrader.dll`
doubles their features (two raids, two sets of loot buttons). Use one or the other.

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`. `SE2Core\` is MIT - see `SE2Core\LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\` (local only - nothing is uploaded).

Layout: `Game\<Prototype>\` holds the only code that touches the game, `HostileScavengers\` and
`WanderingTrader\` hold their own logic and settings, and `SE2Core\` is the shared core.
