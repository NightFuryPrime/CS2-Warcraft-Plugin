# Technical Behavior

This page is for server owners and coders who need to understand how the plugin behaves at runtime without reading every implementation file.

For deeper implementation notes, use [Developer Guide](Developer-Guide). For saved player data, use [Player Data and Persistence](Player-Data-and-Persistence).

## Lifecycle overview

### Load

On load, the plugin:

1. Loads localization files.
2. Generates the XP curve.
3. Initializes the SQLite database.
4. Registers built-in races and any custom hero classes.
5. Initializes effect, cooldown, bot-ultimate, and advert systems.
6. Registers commands, listeners, event hooks, and the weapon-acquire virtual hook.
7. Starts a repeating autosave timer.

### Unload

On unload, the plugin:

- releases active menus by restoring movement
- disposes the event system
- stops bot and advert helpers
- kills the autosave timer
- saves clients
- disposes the database
- unloads the volume fix helper
- clears bulk effect and silent-footstep state

## Spawn behavior

Player spawn is split into two phases:

1. The race gets its spawn event and can run race-specific logic.
2. Once the pawn is ready, the plugin applies default appearance, persistent items, and weapon insurance restore logic.

This matters because several race effects need a valid pawn body or skeleton before they can safely apply models, scale, health, armor, or movement state.

## Round behavior

### Round start

At round start, the plugin:

- resets per-race cooldowns on the next frame
- prints round info or opens the skills menu if points are available
- prints owned persistent items
- optionally sends ability benefit summaries

### Round end

At round end, the plugin:

- destroys effects flagged for round-end cleanup
- awards winning-team round XP to non-bot human players
- saves player progress for valid non-bot players

## Damage and death behavior

### Pre-damage pipeline

Before pawn health or armor is reduced, `EventSystem` hooks CounterStrikeSharp's `Listeners.OnPlayerTakeDamagePre` listener to evaluate:

- `Shadowblade` Evasion and `Talisman of Evasion` (cancels incoming damage cleanly with `HookResult.Handled`)
- `Deathbound Bulwark` (scales `CTakeDamageInfo.Damage` pre-hit)
- `Rogue` Smokebomb lethal interception (intercepts otherwise lethal hits before death)

### Hurt pipeline

The event system turns `EventPlayerHurt` into two Warcraft-facing paths:

- attacker-side `EventPlayerHurtOther`
- victim-side `EventPlayerHurt`

This lets races and items participate in:

- bonus damage
- on-hit poison or slow
- reflection
- armor stripping
- other hurt-time passives

Scripted damage applied via `Warcraft.TakeDamage` is tracked via `PendingScriptedHurt` so deferred nested `EventPlayerHurt` callbacks and `SuppressesWeaponOnHitProcs` suppress recursive weapon-hit triggers (for example preventing `Blademail` or scripted DoTs from re-triggering weapon on-hit passives or reflecting infinitely).

### Death pipeline

On death, the plugin:

- awards kill XP
- awards assist XP
- lets race-specific kill and death handlers run
- destroys effects flagged for death cleanup
- snapshots Weapon Insurance loadouts
- processes queued class changes if needed

## Class switching behavior

Class changes are designed to keep per-race persistence safe.

The current implementation:

1. Saves the old race state.
2. Clears active race effects and cooldown state.
3. Saves the new current race name explicitly in the database.
4. Reloads the destination race from the database.
5. Swaps the live Warcraft player object on `Server.NextFrame()`.
6. Reapplies preserved persistent items if the player is alive.

If the destination race cannot be reloaded, the plugin tries to revert the active race in the database.

## Persistence details

SQLite tables:

- `players`
  - stores `steamid`, `currentRace`, and last stored `name`
- `raceinformation`
  - stores XP, level, amount-to-level, and four ability levels per `steamid + racename`

Autosave behavior:

- repeating save timer every `120` seconds by default
- round-end save
- map-end save when match reset is disabled
- disconnect save

The full write-behind model is documented in [Player Data and Persistence](Player-Data-and-Persistence).

## Item behavior internals

- Persistent items live in `WarcraftPlayer.Items` while the player is connected.
- Instant items apply immediately and are not stored.
- `ApplyItems()` re-runs the persistent item effects on spawn.
- Item hooks can respond to attacker-side and victim-side hurt events.

Persistent shop items are not currently stored in SQLite. Weapon Insurance is separate from the normal persistent inventory. It tracks a one-shot token and stores purchased weapon names between death and next spawn.

## Bot behavior

- Bots are created with a random race from the currently registered race list.
- Bot race progress starts fresh in memory.
- Bots auto-spend skill points on level-up.
- Bot ultimates are managed by a dedicated controller if enabled in config.

## Derived player state and invisibility

- `DerivedPlayerStateManager` separates true player baselines (speed, gravity, max health) from additive/multiplicative class and item modifiers so stacked effects remove cleanly without corrupting baselines.
- `MaintainActiveStates()` re-enforces active slow/freeze modifiers against CS2's `+0.4/s` velocity recovery, while `PeekVelocity()` exposes the true pre-freeze velocity for ice/freeze effects.
- `WarcraftInvisibilityManager` coordinates invisibility sources across classes and restricts `CheckTransmit` entity culling to opacity `>= 0.99f` so partial alpha invisibility renders properly.

## Safe entity, effect, and menu lifecycle

- `Warcraft.DispatchSpawnWithModel` passes `CEntityKeyValues("model", ...)` before `DispatchSpawn` to avoid engine staging-list asserts and model-less prop warnings.
- `EffectManager` runs a final `OnTick()` before effect expiry so duration-end ticks are not skipped, and guards re-entrant `Destroy()` calls via `IsRemoved`.
- Menu timers use `TimerFlags.STOP_ON_MAPCHANGE`, and `CS2MenuManager` supports O(1) `SeekToItem`, handle-based session keys when `SteamID == 0`, and skipping `MySQL` initialization when `Host` is empty.

## Precache and resources

The plugin precaches:

- core shared models and sounds
- particle resources
- per-race preload resources
- custom hero resource manifests

This is why some races declare `PreloadResources`, especially when they spawn custom props, projectiles, or models.

## Custom heroes

Custom heroes are loaded from:

```text
WarcraftPlugin/CustomHeroes/*.cs
```

Behavior:

- custom source files are compiled and loaded at runtime
- the plugin watches for file timestamp changes
- a change triggers a plugin reload by touching the DLL timestamp
- optional resource manifests can be provided through `.resources` files or `resources.txt`

## Event-safety notes

- Game events are handled within the event system and race event bindings.
- Delayed spawn follow-up work is routed through safe non-event entry points instead of reusing expired game event instances.
- Native function hooks that are not managed by `BasePlugin` are explicitly cleaned up on dispose.

## Debugging tips

If behavior looks wrong on a live server, check these areas first:

1. `WarcraftPlugin.json` for disabled races, altered thresholds, or item overrides.
2. `database.db` for stale or unexpected stored race progression.
3. class-specific spawn code for effects that require a ready pawn.
4. hot reload paths if behavior duplicates after plugin reloads.

## Logging and crash forensics

The plugin keeps persistent diagnostics on disk so crash investigation does not depend entirely on live console output.

Default log folder:

```text
addons/counterstrikesharp/plugins/WarcraftPlugin/logs
```

Files:

- `warcraft-YYYYMMDD.log`
  - daily persistent log output
- `warcraft-breadcrumbs.log`
  - rolling breadcrumb history for risky execution paths (flushed asynchronously via a background writer channel)
- `warcraft-last-breadcrumb.log`
  - last recorded breadcrumb, useful when the server process dies before normal exception logging

`PerformanceDiagnostics` also records event and tick timings into a bounded ring buffer only while a `perf.capture` window is active, reporting min/avg/p95/max latencies without accumulating unbounded memory.

The breadcrumb system is especially useful for server-level crashes because native engine faults often do not produce a managed plugin exception. The plugin writes breadcrumbs before high-risk areas such as:

- native ray tracing
- scripted damage application
- summon activation and updates
- spawn-time class transition flow

Recommended crash workflow:

1. Reproduce the crash once.
2. Open `warcraft-last-breadcrumb.log` first.
3. Match that breadcrumb with the surrounding entries in the current daily log.
4. Narrow the issue to the responsible subsystem before testing code changes.

This does not guarantee a full stack trace for an engine crash, but it significantly improves the odds of finding the last plugin-controlled operation before the process died.

For a reproducible gameplay problem, see [Debugging and Troubleshooting](Debugging-and-Troubleshooting) for targeted captures and how to correlate them with these logs.
