# Debugging and Troubleshooting

Warcraft 4.3.1 adds timed debug captures for server operators. Normal warnings, errors, and crash breadcrumbs remain on even when detailed debugging is off.

## Capture a bug

1. Start a capture from server console or RCON with `css_wcdebug on`. In game, use `!wcdebug on` with `@css/root`.
2. Reproduce the problem once. Start with a narrow filter on a busy server so the output is easier to read.
3. Run `css_wcdebug off`, then `css_wcdebug status`. Wait for `stopped` rather than `flushing`, and open the file shown after `file=`.

`css_wcdebug on` captures all four categories for 60 seconds. Durations can be 10 to 300 seconds. Only one capture can run at a time. It ends on timeout, map change, plugin unload, or disconnect of a player selected with `slot=`. A replacement connection in the same slot does not inherit the capture. If you use both `slot=` and `hero=`, both filters must match. Run without a filter when you need to see events from both an attacker and a victim, or model precache requests without a player owner.

For problems during startup, set `"EnableDebugLogs": true` in the Warcraft plugin config, then restart the test server or reload the plugin. This starts one 60-second capture at load; it does not enable continuous logging. Restore `false` when you no longer need startup captures.

## Example commands

| Symptom | Server console or RCON command | What to look for |
| --- | --- | --- |
| Tinker drone spawns but won't fire | `css_wcdebug on models,abilities,functions 90 hero=tinker` | `model.spawn` identifies the requested asset and entity. `tinker.drone_shot` explains a rejection such as `blocked_by_wall`, `target_out_of_range`, or `trace_failed`. A `selected` outcome means the target passed line of sight, not that it lost HP. |
| Ranger ultimate does nothing | `css_wcdebug on abilities,functions 60 hero=ranger` | Look for `ultimate` with `not_learned` or `on_cooldown`. If the handler ran, check `ranger.arrowstorm` for the selected center and look for damage records after the cast. |
| Rogue seems to take no damage | `css_wcdebug on abilities,functions 60` | Match `rogue.smokebomb` and `damage.scripted` by `operationId`. `damage_prevented` means a defense blocked the hit, not that the damage helper failed. An unfiltered capture can include both sides of the hit. |
| Shapeshifter disguise or prop has the wrong model | `css_wcdebug on models,gameplay 60 hero=shapeshifter` | Compare `details.asset` with `details.observedModel` when present. `entity_valid` confirms a server-side entity, not that the client rendered it correctly. |
| One player reports that their class did not change | `css_wcdebug on gameplay,functions 90 slot=3` | Replace `3` with the player's current server slot. Look for `class.change`: `requested` is not a completed switch; `class_installed` indicates the new class was applied. |

## Read the capture

Each file contains one JSON object per line. A header identifies the capture and filters. Event lines include UTC time, map, tick, category, operation, outcome, reason, and optional details. In this illustrative record, the drone found a target, but a wall blocked the shot:

```json
{"utc":"2026-11-28T16:21:04Z","map":"de_dust2","tick":592,"category":"abilities","operationId":42,"operation":"tinker.drone_shot","outcome":"rejected","reason":"blocked_by_wall","slot":3,"hero":"tinker","details":{"ability":0,"target":173}}
```

To show all records for operation `42` in Windows PowerShell, replace the example path with the one printed by `css_wcdebug status`:

```powershell
$capture = 'C:\Path\To\warcraft-debug-20261128T162100Z-01ab23cd45ef.jsonl'
Get-Content -LiteralPath $capture |
    ForEach-Object { ConvertFrom-Json -InputObject $_ } |
    Where-Object { $_.operationId -eq 42 } |
    Select-Object utc, tick, category, operation, outcome, reason
```

An operation ID is only meaningful within its capture file. Check the final summary for `written`, `dropped`, and the stop reason. On a busy server, sampling or a full queue can omit records; an absent line is not proof an action never occurred. Try a shorter or narrower capture. An absent summary can mean that the process stopped before the writer flushed.

## Find and share logs

Paths are relative to the dedicated server's `game/csgo/` directory:

| Need | File or command |
| --- | --- |
| Trace an ability or model decision | `addons/counterstrikesharp/plugins/WarcraftPlugin/logs/warcraft-debug-*.jsonl` |
| Check Warcraft warnings or exceptions | `addons/counterstrikesharp/plugins/WarcraftPlugin/logs/warcraft-YYYYMMDD.log` |
| Investigate a sudden native crash | Start with `warcraft-last-breadcrumb.log` in the same Warcraft log directory, then compare `warcraft-breadcrumbs.log`, the daily log, and any crash dump |
| Check loader or plugin initialization | `addons/counterstrikesharp/logs/` |
| Measure a slowdown rather than explain a gameplay decision | Run `perf.capture 60` and read its timing report in the normal Warcraft log |

A breadcrumb identifies the last recorded operation; it does not establish the cause of a crash. Match UTC timestamps across logs, and record the server OS, CS2 build, CounterStrikeSharp and Warcraft versions, map, hero and ability, reproduction steps, and expected versus actual result. Include the shortest relevant excerpt and its operation ID. Redact player names or IDs, IP addresses, passwords, and tokens from server logs before sharing them.
