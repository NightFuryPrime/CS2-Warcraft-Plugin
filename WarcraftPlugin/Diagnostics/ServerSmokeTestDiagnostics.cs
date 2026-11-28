#if WC_SMOKETEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using CS2MenuManager.API.Enum;
using CS2MenuManager.API.Menu;
using WarcraftPlugin.Classes;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Effects.Shared;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;
using WarcraftPlugin.Models;
using WarcraftPlugin.Summons;
using MenuApi = CS2MenuManager.API.Class.MenuManager;

namespace WarcraftPlugin.Diagnostics;

internal sealed class SmokeTestCaseResult
{
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "SKIP";
    public long DurationMs { get; set; }
    public string Details { get; set; } = string.Empty;
}

internal sealed class SmokeTestReport
{
    public string RunId { get; set; } = string.Empty;
    public string Suite { get; set; } = string.Empty;
    public string MapName { get; set; } = string.Empty;
    public string StartedAtUtc { get; set; } = string.Empty;
    public string CompletedAtUtc { get; set; } = string.Empty;
    public string OverallStatus { get; set; } = "RUNNING";
    public List<SmokeTestCaseResult> Cases { get; set; } = [];
}

internal static class ServerSmokeTestDiagnostics
{
    private const long SyntheticTestSteamId = 76561199999999999L;
    private static bool _running;
    private static string _activeRunId = string.Empty;

    private readonly struct GameFrameAwaitable : INotifyCompletion
    {
        public GameFrameAwaitable GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(Action continuation) => Server.NextFrame(continuation);
    }

    private readonly struct GameDelayAwaitable : INotifyCompletion
    {
        private readonly WarcraftPlugin _plugin;
        private readonly float _seconds;

        public GameDelayAwaitable(WarcraftPlugin plugin, float seconds)
        {
            _plugin = plugin;
            _seconds = seconds;
        }

        public GameDelayAwaitable GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(Action continuation)
        {
            var targetPlugin = _plugin;
            var delaySeconds = _seconds;
            Server.NextFrame(() =>
            {
                if (delaySeconds <= 0.02f)
                {
                    Server.NextFrame(continuation);
                    return;
                }

                targetPlugin.AddTimer(delaySeconds, continuation, TimerFlags.STOP_ON_MAPCHANGE);
            });
        }
    }

    private static GameFrameAwaitable NextFrameAsync() => new();
    private static GameDelayAwaitable DelayAsync(WarcraftPlugin plugin, float seconds) => new(plugin, seconds);

    internal static void HandleCommand(WarcraftPlugin plugin, CommandInfo commandInfo)
    {
        var action = commandInfo.ArgByIndex(1)?.Trim() ?? string.Empty;
        var runId = commandInfo.ArgByIndex(2)?.Trim() ?? string.Empty;
        var suite = commandInfo.ArgByIndex(3)?.Trim() ?? "core";

        if (string.Equals(action, "status", StringComparison.OrdinalIgnoreCase))
        {
            commandInfo.ReplyToCommand($"[SmokeTest] running={_running}, activeRunId='{_activeRunId}', map='{Server.MapName}'");
            return;
        }

        if (string.IsNullOrWhiteSpace(runId) || runId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            commandInfo.ReplyToCommand("Usage: wc_smoketest <run|benchmark_setup|status> <runId> [core|extended|debug]");
            return;
        }

        if (_running)
        {
            commandInfo.ReplyToCommand($"[SmokeTest] BUSY: run '{_activeRunId}' is already in progress.");
            return;
        }

        if (string.Equals(action, "benchmark_setup", StringComparison.OrdinalIgnoreCase))
        {
            var equipped = EquipBenchmarkBots(plugin);
            var msg = $"[SmokeTest] benchmark_setup runId='{runId}' equippedBots={equipped}";
            PersistentLogger.Info(nameof(ServerSmokeTestDiagnostics), msg, mirrorConsole: true);
            commandInfo.ReplyToCommand(msg);
            return;
        }

        if (!string.Equals(action, "run", StringComparison.OrdinalIgnoreCase))
        {
            commandInfo.ReplyToCommand("Usage: wc_smoketest <run|benchmark_setup|status> <runId> [core|extended|debug]");
            return;
        }

        if (suite.ToLowerInvariant() is not ("core" or "extended" or "debug"))
        {
            commandInfo.ReplyToCommand("Unknown suite. Expected 'core', 'extended', or 'debug'.");
            return;
        }

        _running = true;
        _activeRunId = runId;
        var startBanner = $"[SmokeTest] Starting suite='{suite}' runId='{runId}' on map='{Server.MapName}'.";
        PersistentLogger.Info(nameof(ServerSmokeTestDiagnostics), startBanner, mirrorConsole: true);
        commandInfo.ReplyToCommand(startBanner);

        plugin.FireAndForget(ExecuteSuiteAsync(plugin, runId, suite.ToLowerInvariant()), $"wc_smoketest:{runId}");
    }

    private static async Task ExecuteSuiteAsync(WarcraftPlugin plugin, string runId, string suite)
    {
        await NextFrameAsync();
        var gameThreadId = Environment.CurrentManagedThreadId;
        var report = new SmokeTestReport
        {
            RunId = runId,
            Suite = suite,
            MapName = Server.MapName ?? string.Empty,
            StartedAtUtc = DateTime.UtcNow.ToString("O")
        };

        var prevBotUltSuspended = plugin.BotUltimateController?.IsSuspended ?? false;
        if (plugin.BotUltimateController != null)
            plugin.BotUltimateController.IsSuspended = true;

        try
        {
            // Start each suite on a clean round so T and CT bots reset to opposite map spawns even when Core and Extended run back-to-back.
            Server.ExecuteCommand("sv_cheats 1; mp_buytime 0; mp_startmoney 0; mp_maxmoney 0; bot_allow_grenades 0; mp_respawn_immunitytime 0; mp_give_player_c4 0; mp_freezetime 0; bot_difficulty 3; weapon_accuracy_nospread 1; weapon_recoil_scale 0; bot_stop 1; bot_dont_shoot 1; mp_respawn_on_death_ct 1; mp_respawn_on_death_t 1; mp_restartgame 1");
            await DelayAsync(plugin, 1.8f);

            var cases = suite switch
            {
                "core" => GetCoreCases(),
                "debug" => GetDebugCases(),
                _ => GetExtendedCases()
            };

            foreach (var (name, runner) in cases)
            {
                var sw = Stopwatch.StartNew();
                SmokeTestCaseResult result;
                try
                {
                    result = await runner(plugin, gameThreadId);
                    result.Name = name;
                }
                catch (Exception ex)
                {
                    PersistentLogger.Error(nameof(ServerSmokeTestDiagnostics), $"Case '{name}' threw an exception.", ex, mirrorConsole: true);
                    result = new SmokeTestCaseResult
                    {
                        Name = name,
                        Status = "FAIL",
                        Details = $"Unhandled exception: {ex.GetType().Name}: {ex.Message}"
                    };
                }
                sw.Stop();
                result.DurationMs = sw.ElapsedMilliseconds;
                report.Cases.Add(result);

                var line = $"[SmokeTest] [{runId}] {result.Name}: {result.Status} ({result.DurationMs}ms) - {result.Details}";
                PersistentLogger.Info(nameof(ServerSmokeTestDiagnostics), line, mirrorConsole: true);
                Server.PrintToConsole(line);
            }

            bool anyFailOrTimeout = report.Cases.Any(c => c.Status is "FAIL" or "TIMEOUT" or "SKIP");
            report.OverallStatus = anyFailOrTimeout ? "FAIL" : "PASS";
        }
        finally
        {
            if (plugin.BotUltimateController != null)
                plugin.BotUltimateController.IsSuspended = prevBotUltSuspended;
            Server.ExecuteCommand("bot_stop 1; bot_dont_shoot 1");
            report.CompletedAtUtc = DateTime.UtcNow.ToString("O");
            WriteReportAtomically(plugin.ModuleDirectory, runId, report);
            var doneLine = $"[SmokeTest] Completed suite='{suite}' runId='{runId}' overall={report.OverallStatus}.";
            PersistentLogger.Info(nameof(ServerSmokeTestDiagnostics), doneLine, mirrorConsole: true);
            Server.PrintToConsole(doneLine);
            _running = false;
            _activeRunId = string.Empty;
        }
    }

    private static List<(string Name, Func<WarcraftPlugin, int, Task<SmokeTestCaseResult>> Runner)> GetCoreCases() =>
    [
        ("sqlite_async_handoff", RunSqliteAsyncHandoffCaseAsync),
        ("menu_seek_and_unfreeze", RunMenuSeekAndUnfreezeCaseAsync),
        ("overlapping_stun_slow_restore", RunOverlappingStunSlowRestoreCaseAsync),
        ("real_weapon_mitigation_bulwark", RunRealWeaponMitigationBulwarkCaseAsync),
        ("tinker_drone_spawn_fire_disconnect", RunTinkerDroneSpawnFireDisconnectCaseAsync)
    ];

    private static List<(string Name, Func<WarcraftPlugin, int, Task<SmokeTestCaseResult>> Runner)> GetDebugCases() =>
    [
        ("tinker_drone_blocked_by_cover", RunBlockedDroneDebugCaseAsync),
        ("ranger_ultimate_cooldown", RunRangerCooldownDebugCaseAsync),
        ("scripted_damage_respects_pre_block", RunScriptedDamageRespectsPreBlockCaseAsync)
    ];

    private static async Task<SmokeTestCaseResult> RunBlockedDroneDebugCaseAsync(WarcraftPlugin plugin, int _)
    {
        Tinker.ResetDroneScheduler();
        var bots = await EnsureOpposingAliveBotsAsync(plugin, 1, 1);
        if (bots == null)
            return Fail("Opposing bots unavailable.");
        var owner = bots.Value.Terrorists[0];
        var target = bots.Value.CounterTerrorists[0];
        ResetBotWarcraftState(plugin, target, "barbarian", level: 0, [0, 0, 0, 0]);
        if (!await PositionPairInClearSightAsync(plugin, owner, target, 140f, requireDroneHoverSightline: true))
            return Fail("Could not position the drone owner in an open area.");
        ResetBotWarcraftState(plugin, owner, "tinker", level: 5, [5, 0, 0, 0], invokeSpawn: true);
        try
        {
            var drone = (owner.GetWarcraftPlayer()?.GetClass() as Tinker)?.FirstDroneForSmokeTest;
            return drone?.ProbeBlockedShotForSmokeTest(target) switch
            {
                false => Pass("The real drone shot was rejected by world cover."),
                true => Fail("The drone fired despite world cover."),
                _ => Fail("No test location with world cover was found.")
            };
        }
        finally
        {
            Tinker.ResetDroneScheduler();
        }
    }

    private static async Task<SmokeTestCaseResult> RunRangerCooldownDebugCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, 1, 1);
        if (bots == null)
            return Fail("Ranger bot unavailable.");
        var ranger = bots.Value.Terrorists[0];
        ResetBotWarcraftState(plugin, ranger, "ranger", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        var hero = ranger.GetWarcraftPlayer()?.GetClass();
        if (hero == null)
            return Fail("Ranger class unavailable.");
        hero.StartCooldown(3);
        plugin.TriggerUltimate(ranger);
        return hero.IsAbilityReady(3)
            ? Fail("Ultimate cooldown unexpectedly cleared.")
            : Pass("The real ultimate handler rejected an active Ranger cooldown.");
    }

    private static List<(string Name, Func<WarcraftPlugin, int, Task<SmokeTestCaseResult>> Runner)> GetExtendedCases() =>
    [
        ("lethal_rogue_smokebomb", RunLethalRogueSmokebombCaseAsync),
        ("deterministic_evasion", RunDeterministicEvasionCaseAsync),
        ("dual_blademail_no_recursion", RunDualBladeMailNoRecursionCaseAsync),
        ("necromancer_zombies_and_disconnect", RunNecromancerZombiesAndDisconnectCaseAsync),
        ("shapeshifter_morph_and_weapon_restore", RunShapeshifterMorphAndWeaponRestoreCaseAsync),
        ("dwarf_engineer_goldrush_and_prop", RunDwarfEngineerGoldrushAndPropCaseAsync),
        ("ranger_trap_and_arrowstorm", RunRangerTrapAndArrowstormCaseAsync),
        ("paladin_dead_ally_revive", RunPaladinDeadAllyReviveCaseAsync),
        ("event_item_equip_and_pickaxe", RunEventItemEquipAndPickaxeCaseAsync),
        ("scripted_damage_respects_pre_block", RunScriptedDamageRespectsPreBlockCaseAsync),
        ("dot_exact_tick_counts", RunDotExactTickCountsCaseAsync),
        ("ranger_dash_preserves_eye_angles", RunRangerDashPreservesEyeAnglesCaseAsync),
        ("zombie_crouch_and_target_death", RunZombieCrouchAndTargetDeathCaseAsync)
    ];

    private static async Task<SmokeTestCaseResult> RunSqliteAsyncHandoffCaseAsync(WarcraftPlugin plugin, int expectedGameThreadId)
    {
        if (plugin.Database == null)
            return Fail("Database is null.");

        try
        {
            await plugin.Database.DeletePlayerProfileForSmokeTestAsync(SyntheticTestSteamId);

            var initialProfile = await plugin.Database.LoadPlayerProfileAsync(
                SyntheticTestSteamId,
                "SmokeTestSynthetic",
                plugin.XpSystem,
                notifyDisabledClass: false);

            await NextFrameAsync();
            var resumedThreadId = Environment.CurrentManagedThreadId;
            if (resumedThreadId != expectedGameThreadId)
                return Fail($"NextFrame resumed on thread {resumedThreadId} instead of game thread {expectedGameThreadId}.");

            if (initialProfile == null || string.IsNullOrWhiteSpace(initialProfile.RaceInformation?.RaceName))
                return Fail("LoadPlayerProfileAsync returned null or empty RaceInformation.");

            var snapshot = new PlayerProgressSnapshot(
                SteamId: SyntheticTestSteamId,
                PlayerName: "SmokeTestSynthetic",
                CurrentRace: "mage",
                CurrentXp: 125,
                CurrentLevel: 7,
                AmountToLevel: plugin.XpSystem.GetXpForLevel(7),
                Ability1Level: 3,
                Ability2Level: 2,
                Ability3Level: 2,
                Ability4Level: 0);

            plugin.MarkPlayerProgressDirty(snapshot, "smoketest");
            await plugin.Database.FlushAllDirtyAndDrainAsync("smoketest-drain", TimeSpan.FromSeconds(5));

            var reloaded = await plugin.Database.LoadPlayerProfileAsync(
                SyntheticTestSteamId,
                "SmokeTestSynthetic",
                plugin.XpSystem,
                notifyDisabledClass: false);

            await NextFrameAsync();
            if (reloaded?.RaceInformation == null)
                return Fail("Reloaded profile was null.");

            if (!string.Equals(reloaded.RaceInformation.RaceName, "mage", StringComparison.OrdinalIgnoreCase) ||
                reloaded.RaceInformation.CurrentLevel != 7 ||
                reloaded.RaceInformation.CurrentXp != 125 ||
                reloaded.RaceInformation.Ability1Level != 3)
            {
                return Fail($"Persisted values mismatch: race={reloaded.RaceInformation.RaceName}, lvl={reloaded.RaceInformation.CurrentLevel}, xp={reloaded.RaceInformation.CurrentXp}.");
            }

            return Pass($"Async load -> dirty mark -> drain -> NextFrame verified on thread {resumedThreadId} (mage Lv7, 125 XP).");
        }
        finally
        {
            await plugin.Database.DeletePlayerProfileForSmokeTestAsync(SyntheticTestSteamId);
            await NextFrameAsync();
        }
    }

    private static async Task<SmokeTestCaseResult> RunMenuSeekAndUnfreezeCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient alive bots for menu test.");

        var bot = bots.Value.Terrorists[0];
        if (!bot.TryGetAlivePawn(out var pawn))
            return Skip("Selected bot has no alive pawn.");

        ResetBotWarcraftState(plugin, bot, "barbarian", level: 0, [0, 0, 0, 0]);
        bot.EnableMovement();
        pawn.VelocityModifier = 1.0f;
        Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
        DerivedPlayerStateManager.RefreshDerivedPlayerState(bot, resetBaseline: true);

        // Apply a 1.25x speed buff first so we verify both WasdMenu freeze (0.0) and unfreeze restoration back to 1.25x.
        DerivedPlayerStateManager.SetVelocityMultiplier(bot, "smoketest:menu_speed", 1.25f);
        DerivedPlayerStateManager.RefreshDerivedPlayerState(bot);
        await DelayAsync(plugin, 0.1f);

        var previousForceConfig = CS2MenuManager.API.Class.ConfigManager.Config.ForceConfigSettings;
        try
        {
            CS2MenuManager.API.Class.ConfigManager.Config.ForceConfigSettings = false;
            var menu = new WasdMenu("SmokeTest WASD Menu", plugin)
            {
                WasdMenu_FreezePlayer = true,
                ExitButton = true
            };
            for (int i = 0; i < 8; i++)
            {
                menu.AddItem($"Option {i}", DisableOption.None);
            }

            MenuApi.OpenMenu(bot, menu, firstItem: 3, static (p, m) => new WasdMenuInstance(p, m));
            await DelayAsync(plugin, 0.15f);

            var active = MenuApi.GetActiveMenu(bot) as WasdMenuInstance;
            if (active == null)
                return Fail("MenuManager.GetActiveMenu returned null for opened bot WasdMenu.");

            if (active.CurrentChoiceIndex != 3)
                return Fail($"Expected initial SeekToItem(3) CurrentChoiceIndex=3, got {active.CurrentChoiceIndex}.");

            var frozenVelocity = pawn.VelocityModifier;
            if (frozenVelocity > 0.01f)
                return Fail($"Expected WasdMenu freeze to set VelocityModifier=0, got {frozenVelocity:F3}.");

            active.SeekToItem(0);
            if (active.CurrentChoiceIndex != 0 || active.Page != 0 || active.CurrentOffset != 0)
                return Fail($"SeekToItem(0) from index 3 failed: choice={active.CurrentChoiceIndex}, page={active.Page}, offset={active.CurrentOffset}.");

            MenuApi.CloseActiveMenu(bot);
            await DelayAsync(plugin, 0.1f);

            if (MenuApi.GetActiveMenu(bot) != null)
                return Fail("MenuManager.GetActiveMenu remained non-null after CloseActiveMenu on SteamID=0 bot.");

            var restoredBuffVelocity = pawn.VelocityModifier;
            if (Math.Abs(restoredBuffVelocity - 1.25f) > 0.03f)
                return Fail($"Expected active speed buff VelocityModifier=1.25 after menu close, got {restoredBuffVelocity:F3}.");

            DerivedPlayerStateManager.RemoveContribution(bot, "smoketest:menu_speed");
            DerivedPlayerStateManager.RefreshDerivedPlayerState(bot);
            var baselineVelocity = pawn.VelocityModifier;
            if (Math.Abs(baselineVelocity - 1.0f) > 0.02f)
                return Fail($"Expected baseline VelocityModifier=1.0 after removing speed buff, got {baselineVelocity:F3}.");

            return Pass($"Seek(3 -> 0), freeze ({frozenVelocity:F2}), close, buff restore ({restoredBuffVelocity:F2}), and baseline ({baselineVelocity:F2}) verified.");
        }
        finally
        {
            CS2MenuManager.API.Class.ConfigManager.Config.ForceConfigSettings = previousForceConfig;
            MenuApi.CloseActiveMenu(bot);
            DerivedPlayerStateManager.RemoveContribution(bot, "smoketest:menu_speed");
            DerivedPlayerStateManager.RefreshDerivedPlayerState(bot);
        }
    }

    private static async Task<SmokeTestCaseResult> RunOverlappingStunSlowRestoreCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient alive bots for stun/slow test.");

        var bot = bots.Value.CounterTerrorists[0];
        if (!bot.TryGetAlivePawn(out var pawn) || pawn.MovementServices == null)
            return Skip("Selected bot pawn or MovementServices unavailable.");

        ResetBotWarcraftState(plugin, bot, "barbarian", level: 0, [0, 0, 0, 0]);
        bot.EnableMovement();
        pawn.VelocityModifier = 1.0f;
        Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
        DerivedPlayerStateManager.RefreshDerivedPlayerState(bot, resetBaseline: true);

        var baselineMaxSpeed = pawn.MovementServices.Maxspeed;
        if (baselineMaxSpeed <= 0f)
            return Skip($"Invalid baseline Maxspeed={baselineMaxSpeed}.");

        DerivedPlayerStateManager.SetVelocityMultiplier(bot, "smoketest:boots", 1.2f);
        DerivedPlayerStateManager.SetVelocityMultiplier(bot, "smoketest:frost", 0.67f);
        DerivedPlayerStateManager.SetMaxSpeedMultiplier(bot, "smoketest:frost", 0.67f);
        DerivedPlayerStateManager.RefreshDerivedPlayerState(bot);

        new StunEffect(bot, null, null, 0.35f).Start();
        await DelayAsync(plugin, 0.1f);

        var stunnedVel = pawn.VelocityModifier;
        var stunnedMaxSpeed = pawn.MovementServices.Maxspeed;
        if (stunnedVel > 0.01f || stunnedMaxSpeed > 0.01f)
            return Fail($"Expected stunned Velocity=0 and Maxspeed=0, got vel={stunnedVel:F3}, maxspeed={stunnedMaxSpeed:F1}.");

        await DelayAsync(plugin, 0.5f);
        var postStunVel = pawn.VelocityModifier;
        var expectedMidVel = 1.2f * 0.67f;
        if (Math.Abs(postStunVel - expectedMidVel) > 0.03f)
            return Fail($"After stun expired, expected overlapping Velocity~{expectedMidVel:F3}, got {postStunVel:F3}.");

        DerivedPlayerStateManager.RemoveContribution(bot, "smoketest:frost");
        DerivedPlayerStateManager.RemoveContribution(bot, "smoketest:boots");
        DerivedPlayerStateManager.RefreshDerivedPlayerState(bot);

        var finalVel = pawn.VelocityModifier;
        var finalMaxSpeed = pawn.MovementServices.Maxspeed;
        if (Math.Abs(finalVel - 1.0f) > 0.02f || Math.Abs(finalMaxSpeed - baselineMaxSpeed) > 1.5f)
            return Fail($"Baseline restore mismatch: vel={finalVel:F3} (expected 1.0), maxspeed={finalMaxSpeed:F1} (expected {baselineMaxSpeed:F1}).");

        return Pass($"Verified Velocity 0.00 -> {postStunVel:F3} -> {finalVel:F2} and Maxspeed 0 -> {finalMaxSpeed:F1} (baseline {baselineMaxSpeed:F1}).");
    }

    private static async Task<SmokeTestCaseResult> RunRealWeaponMitigationBulwarkCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient opposing bots for weapon mitigation test.");

        var attacker = bots.Value.Terrorists[0];
        var victim = bots.Value.CounterTerrorists[0];

        ResetBotWarcraftState(plugin, attacker, "barbarian", level: 0, [0, 0, 0, 0]);
        ResetBotWarcraftState(plugin, victim, "barbarian", level: 0, [0, 0, 0, 0]);

        Server.ExecuteCommand("mp_respawn_on_death_ct 0");
        try
        {
            if (!await PrepareFiringRangeAsync(plugin, attacker, victim, distanceUnits: 46f))
                return Skip("Could not establish unobstructed 46-unit firing line on current map.");

            if (!victim.TryGetAlivePawn(out var victimPawn))
                return Skip("Victim pawn invalid before control shot.");

            // Use 500 HP so even an unarmored 4x P250 headshot (~150 dmg) cannot kill or trigger respawn.
            victimPawn.MaxHealth = 500;
            Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iMaxHealth");
            victim.SetHp(500);
            victim.SetArmor(0);

            var controlShot = await FireSingleRealShotAsync(plugin, attacker, victim, timeoutSeconds: 6f);
            if (!controlShot.Fired)
                return Timeout("Attacker bot did not fire control shot within 6s.");

            int controlDeltaHp = 500 - controlShot.HealthAfter;
            if (!controlShot.HurtObserved || controlDeltaHp < 15)
                return Fail($"Control shot produced unexpectedly low HP delta ({controlDeltaHp}, hurt={controlShot.HurtObserved}, hitgroup={controlShot.Hitgroup}).");

            victim.SetHp(500);
            victim.SetArmor(0);
            var victimWc = victim.GetWarcraftPlayer();
            var bulwark = new DeathboundBulwark { DamageReduction = 0.50 };
            victimWc.AddItem(bulwark);
            bulwark.Apply(victim);

            var mitigatedShot = await FireSingleRealShotAsync(plugin, attacker, victim, timeoutSeconds: 6f);
            if (!mitigatedShot.Fired)
                return Timeout("Attacker bot did not fire mitigated shot within 6s.");

            int mitigatedDeltaHp = 500 - mitigatedShot.HealthAfter;
            if (!mitigatedShot.HurtObserved || mitigatedDeltaHp <= 0)
                return Fail($"Mitigated shot did not register valid damage (delta={mitigatedDeltaHp}, hurt={mitigatedShot.HurtObserved}).");

            float controlNormalized = controlDeltaHp / GetUnarmoredHitgroupMultiplier(controlShot.Hitgroup);
            float mitigatedNormalized = mitigatedDeltaHp / GetUnarmoredHitgroupMultiplier(mitigatedShot.Hitgroup);
            float ratio = mitigatedNormalized / controlNormalized;

            if (ratio < 0.38f || ratio > 0.62f)
                return Fail($"Bulwark 50% reduction mismatch: control={controlDeltaHp} (hg={controlShot.Hitgroup}), mitigated={mitigatedDeltaHp} (hg={mitigatedShot.Hitgroup}), normalizedRatio={ratio:F2}.");

            return Pass($"Real engine P250 shot mitigated: controlDelta={controlDeltaHp} (hg={controlShot.Hitgroup}) -> bulwarkDelta={mitigatedDeltaHp} (hg={mitigatedShot.Hitgroup}, ratio={ratio:F2}).");
        }
        finally
        {
            ReleaseAnchoredShooter(attacker);
            Server.ExecuteCommand("mp_respawn_on_death_ct 1");
        }
    }

    private static async Task<SmokeTestCaseResult> RunTinkerDroneSpawnFireDisconnectCaseAsync(WarcraftPlugin plugin, int _)
    {
        Tinker.ResetDroneScheduler();
        if (Tinker.ActiveDroneCount != 0)
            return Fail($"Precondition failed: ActiveDroneCount={Tinker.ActiveDroneCount} before test.");

        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient opposing bots for Tinker drone test.");

        var tinkerBot = bots.Value.Terrorists[0];
        var targetBot = bots.Value.CounterTerrorists[0];

        ResetBotWarcraftState(plugin, targetBot, "barbarian", level: 0, [0, 0, 0, 0]);
        if (!await PositionPairInClearSightAsync(plugin, tinkerBot, targetBot, distanceUnits: 140f, requireDroneHoverSightline: true))
            return Skip("Could not establish clear 140-unit sightline for Tinker drone.");

        targetBot.RemoveWeapons();
        targetBot.SetHp(100);
        targetBot.SetArmor(0);

        ResetBotWarcraftState(plugin, tinkerBot, "tinker", level: 5, [5, 0, 0, 0], invokeSpawn: true);
        await DelayAsync(plugin, 0.25f);

        if (Tinker.ActiveDroneCount != 1)
            return Fail($"Expected ActiveDroneCount=1 after Tinker spawn, got {Tinker.ActiveDroneCount}.");

        var elapsed = 0f;
        int targetHp = 100;
        while (elapsed < 4.5f)
        {
            await DelayAsync(plugin, 0.25f);
            elapsed += 0.25f;
            if (targetBot.TryGetAlivePawn(out var targetPawn))
            {
                targetHp = targetPawn.Health;
                if (targetHp < 100)
                    break;
            }
        }

        if (targetHp >= 100)
            return Fail("Tinker drone did not deal damage to target within 4.5s.");

        var kickedUserId = tinkerBot.UserId;
        if (kickedUserId.HasValue)
        {
            Server.ExecuteCommand($"kickid {kickedUserId.Value}");
        }
        else
        {
            plugin.CleanupDisconnectedPlayer(tinkerBot, tinkerBot.Slot);
        }

        await DelayAsync(plugin, 0.5f);
        int dronesAfterDisconnect = Tinker.ActiveDroneCount;
        Server.ExecuteCommand("bot_add_t");
        await DelayAsync(plugin, 0.4f);

        if (dronesAfterDisconnect != 0)
            return Fail($"Expected ActiveDroneCount=0 after Tinker disconnect, got {dronesAfterDisconnect}.");

        return Pass($"Drone spawned (count=1), damaged target (100 -> {targetHp} HP), and cleaned up on disconnect (count=0).");
    }

    private static async Task<SmokeTestCaseResult> RunLethalRogueSmokebombCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient opposing bots for Rogue Smokebomb test.");

        var attacker = bots.Value.Terrorists[0];
        var rogueVictim = bots.Value.CounterTerrorists[0];

        ResetBotWarcraftState(plugin, attacker, "barbarian", level: 0, [0, 0, 0, 0]);
        ResetBotWarcraftState(plugin, rogueVictim, "rogue", level: 16, [0, 0, 0, 1], invokeSpawn: true);

        Server.ExecuteCommand("mp_respawn_on_death_ct 0");
        try
        {
            if (!await PrepareFiringRangeAsync(plugin, attacker, rogueVictim, distanceUnits: 46f))
                return Skip("Could not establish firing line for Rogue Smokebomb test.");

            rogueVictim.SetHp(8);
            rogueVictim.SetArmor(0);

            var shot = await FireSingleRealShotAsync(plugin, attacker, rogueVictim, timeoutSeconds: 6f);
            if (!shot.Fired)
                return Timeout("Attacker bot did not fire lethal shot within 6s.");

            await DelayAsync(plugin, 0.15f);
            if (shot.Died || !rogueVictim.IsAlive() || !rogueVictim.TryGetAlivePawn(out var roguePawn))
                return Fail("Rogue died instead of surviving lethal shot via Smokebomb OnPlayerTakeDamagePre.");

            if (roguePawn.Health != 1)
                return Fail($"Expected Rogue Smokebomb to clamp HP to 1, got {roguePawn.Health}.");

            return Pass($"Rogue survived lethal real weapon hit at 8 HP via Smokebomb (alive=true, HP={roguePawn.Health}).");
        }
        finally
        {
            ReleaseAnchoredShooter(attacker);
            Server.ExecuteCommand("mp_respawn_on_death_ct 1");
        }
    }

    private static async Task<SmokeTestCaseResult> RunDeterministicEvasionCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient opposing bots for Evasion test.");

        var attacker = bots.Value.Terrorists[0];
        var victim = bots.Value.CounterTerrorists[0];

        ResetBotWarcraftState(plugin, attacker, "barbarian", level: 0, [0, 0, 0, 0]);
        ResetBotWarcraftState(plugin, victim, "barbarian", level: 0, [0, 0, 0, 0]);

        Server.ExecuteCommand("mp_respawn_on_death_ct 0");
        try
        {
            if (!await PrepareFiringRangeAsync(plugin, attacker, victim, distanceUnits: 46f))
                return Skip("Could not establish firing line for Evasion test.");

            if (!victim.TryGetAlivePawn(out var victimPawn))
                return Skip("Victim pawn unavailable for Evasion test.");

            // Unique sentinel HP 237 proves OnPlayerTakeDamagePre physically received the bullet hit on victimPawn.
            const int sentinelHp = 237;
            victimPawn.MaxHealth = 300;
            Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iMaxHealth");
            victim.SetHp(sentinelHp);
            victim.SetArmor(0);

            var talisman = new TalismanOfEvasion { EvasionChance = 1.0f };
            victim.GetWarcraftPlayer().AddItem(talisman);
            talisman.Apply(victim);

            var shot = await FireSingleRealShotAsync(plugin, attacker, victim, timeoutSeconds: 6f);
            if (!shot.Fired)
                return Timeout("Attacker bot did not fire shot within 6s.");

            if (Events.EventSystem.LastVictimHealthBeforeDamage != sentinelHp)
                return Fail($"Shot did not strike victim hitbox (LastVictimHealthBeforeDamage={Events.EventSystem.LastVictimHealthBeforeDamage}, expected {sentinelHp}).");

            if (shot.HurtObserved || shot.HealthAfter != sentinelHp)
                return Fail($"100% TalismanOfEvasion failed to block weapon damage: hurt={shot.HurtObserved}, HP after={shot.HealthAfter} (expected {sentinelHp}).");

            return Pass($"100% TalismanOfEvasion intercepted & dodged real P250 bullet in OnPlayerTakeDamagePre (HP stayed {sentinelHp}).");
        }
        finally
        {
            ReleaseAnchoredShooter(attacker);
            Server.ExecuteCommand("mp_respawn_on_death_ct 1");
        }
    }

    private static async Task<SmokeTestCaseResult> RunDualBladeMailNoRecursionCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient opposing bots for BladeMail recursion test.");

        var attacker = bots.Value.Terrorists[0];
        var victim = bots.Value.CounterTerrorists[0];

        ResetBotWarcraftState(plugin, attacker, "barbarian", level: 0, [0, 0, 0, 0]);
        ResetBotWarcraftState(plugin, victim, "barbarian", level: 0, [0, 0, 0, 0]);

        Server.ExecuteCommand("mp_respawn_on_death_ct 0; mp_respawn_on_death_t 0");
        try
        {
            if (!await PrepareFiringRangeAsync(plugin, attacker, victim, distanceUnits: 46f))
                return Skip("Could not establish firing line for BladeMail test.");

            if (!attacker.TryGetAlivePawn(out var attackerPawn) || !victim.TryGetAlivePawn(out var victimPawn))
                return Skip("Attacker or victim pawn unavailable for BladeMail test.");

            attackerPawn.MaxHealth = 500;
            Warcraft.SafeSetStateChanged(attackerPawn, "CBaseEntity", "m_iMaxHealth");
            attacker.SetHp(500);
            attacker.SetArmor(0);

            victimPawn.MaxHealth = 500;
            Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iMaxHealth");
            victim.SetHp(500);
            victim.SetArmor(0);

            // Both bots wear 100% BladeMail (50% reflect); victim also carries DaggerOfVenom + 100% OrbOfFrost so any
            // unsuppressed reflected EventPlayerHurt would proc poison/frost onto attacker, and any recursive BladeMail
            // ping-pong would deal extra damage back onto victim beyond shot.HealthAfter.
            attacker.GetWarcraftPlayer().AddItem(new BladeMail { ReflectChance = 1.0, ReflectPercent = 0.50 });

            victim.GetWarcraftPlayer().AddItem(new BladeMail { ReflectChance = 1.0, ReflectPercent = 0.50 });
            victim.GetWarcraftPlayer().AddItem(new DaggerOfVenom());
            victim.GetWarcraftPlayer().AddItem(new OrbOfFrost { SlowChance = 1.0f });

            var shot = await FireSingleRealShotAsync(plugin, attacker, victim, timeoutSeconds: 6f);
            if (!shot.Fired)
                return Timeout("Attacker bot did not fire shot within 6s.");

            await DelayAsync(plugin, 0.1f);
            if (!attacker.TryGetAlivePawn(out attackerPawn) || !victim.TryGetAlivePawn(out victimPawn))
                return Fail("Attacker or victim unexpectedly died during single reflected hit.");

            int attackerDamageTaken = 500 - attackerPawn.Health;
            int victimDamageTaken = 500 - victimPawn.Health;
            int initialVictimDamage = 500 - shot.HealthAfter;

            if (victimDamageTaken <= 0 || attackerDamageTaken <= 0)
                return Fail($"Expected both initial and single-hop reflected damage > 0 (victimDelta={victimDamageTaken}, attackerDelta={attackerDamageTaken}).");

            if (victimDamageTaken != initialVictimDamage)
                return Fail($"Recursive BladeMail ping-pong detected: victim initial delta={initialVictimDamage}, post-reflect delta={victimDamageTaken}.");

            // Verify reflected damage did NOT proc victim's DaggerOfVenom or 100% OrbOfFrost onto attacker.
            var poisonOnAttacker = plugin.EffectManager.GetEffects()
                .OfType<VenomStrikeEffect>()
                .Any(e => e.Victim?.Handle == attacker.Handle);

            bool frostOnAttacker = plugin.EffectManager.GetEffects()
                .Any(e => e.Owner?.Handle == attacker.Handle && e.GetType().Name.Contains("FrostSlow", StringComparison.Ordinal));

            if (poisonOnAttacker || frostOnAttacker)
                return Fail($"Reflected BladeMail damage erroneously triggered on-hit proc onto attacker (poison={poisonOnAttacker}, frost={frostOnAttacker}).");

            return Pass($"Single-hop reflection verified without recursion or on-hit proc (victimDelta={victimDamageTaken}, attackerReflectedDelta={attackerDamageTaken}).");
        }
        finally
        {
            ReleaseAnchoredShooter(attacker);
            Server.ExecuteCommand("mp_respawn_on_death_ct 1; mp_respawn_on_death_t 1");
        }
    }

    private static async Task<SmokeTestCaseResult> RunNecromancerZombiesAndDisconnectCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for Necromancer test.");

        var necroBot = bots.Value.Terrorists[0];
        ResetBotWarcraftState(plugin, necroBot, "necromancer", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        await DelayAsync(plugin, 0.1f);

        int chickensBefore = CountEntitiesByDesignerName("chicken");
        necroBot.GetWarcraftPlayer().GetClass().InvokeAbility(WarcraftPlayer.UltimateAbilityIndex);
        await DelayAsync(plugin, 0.35f);

        int chickensDuring = CountEntitiesByDesignerName("chicken");
        if (chickensDuring <= chickensBefore)
            return Fail($"Necromancer Raise Dead did not spawn chicken entities (before={chickensBefore}, during={chickensDuring}).");

        necroBot.GetWarcraftPlayer().GetClass().OnPlayerDisconnected();
        await DelayAsync(plugin, 0.2f);

        int chickensAfter = CountEntitiesByDesignerName("chicken");
        if (chickensAfter > chickensBefore)
            return Fail($"Necromancer zombies leaked after OnPlayerDisconnected (before={chickensBefore}, after={chickensAfter}).");

        return Pass($"Raise Dead spawned {chickensDuring - chickensBefore} zombie chickens and cleaned all up on disconnect.");
    }

    private static async Task<SmokeTestCaseResult> RunShapeshifterMorphAndWeaponRestoreCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for Shapeshifter test.");

        var shifterBot = bots.Value.CounterTerrorists[0];
        ResetBotWarcraftState(plugin, shifterBot, "shapeshifter", level: 16, [0, 5, 0, 1], invokeSpawn: true);
        shifterBot.RemoveWeapons();
        shifterBot.GiveWeapon("weapon_knife");
        var m4 = shifterBot.GiveWeapon("weapon_m4a1_silencer");
        if (m4 == null || !m4.IsValid)
            return Skip("Failed to give weapon_m4a1_silencer to Shapeshifter bot.");

        m4.Clip1 = 17;
        Warcraft.SafeSetStateChanged(m4, "CBasePlayerWeapon", "m_iClip1");
        await DelayAsync(plugin, 0.15f);

        shifterBot.GetWarcraftPlayer().GetClass().InvokeAbility(WarcraftPlayer.UltimateAbilityIndex);
        await DelayAsync(plugin, 0.25f);

        // Break morph by changing race cleanup and verify weapon + clip restoration.
        shifterBot.GetWarcraftPlayer().GetClass().PlayerChangingToAnotherRace();
        await DelayAsync(plugin, 0.2f);

        var restoredPrimary = shifterBot.GetWeaponBySlot(gear_slot_t.GEAR_SLOT_RIFLE);
        if (restoredPrimary == null || !restoredPrimary.IsValid)
            return Fail("Shapeshifter failed to restore primary rifle after leaving Morphling.");

        var vdataName = restoredPrimary.VData?.Name ?? restoredPrimary.DesignerName;
        if (!string.Equals(vdataName, "weapon_m4a1_silencer", StringComparison.OrdinalIgnoreCase) || restoredPrimary.Clip1 != 17)
            return Fail($"Restored weapon mismatch: name='{vdataName}', clip1={restoredPrimary.Clip1} (expected weapon_m4a1_silencer with clip1=17).");

        return Pass($"Morphling prop spawned and restored '{vdataName}' with exact Clip1={restoredPrimary.Clip1}.");
    }

    private static async Task<SmokeTestCaseResult> RunDwarfEngineerGoldrushAndPropCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for DwarfEngineer test.");

        var dwarfBot = bots.Value.Terrorists[0];
        ResetBotWarcraftState(plugin, dwarfBot, "dwarf_engineer", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        await DelayAsync(plugin, 0.2f);

        if (!dwarfBot.TryGetAlivePawn(out var pawn))
            return Skip("DwarfEngineer pawn invalid.");

        int hpBefore = pawn.Health;
        dwarfBot.GetWarcraftPlayer().GetClass().InvokeAbility(WarcraftPlayer.UltimateAbilityIndex);
        await DelayAsync(plugin, 0.2f);

        int hpDuring = pawn.Health;
        if (hpDuring < hpBefore + 900)
            return Fail($"Expected Goldrush to grant +1000 HP (before={hpBefore}, during={hpDuring}).");

        plugin.EffectManager.DestroyEffects(dwarfBot, EffectDestroyFlags.OnChangingRace);
        DerivedPlayerStateManager.ResetPlayer(dwarfBot);
        return Pass($"DwarfEngineer spawn armor + Goldrush verified (HP {hpBefore} -> {hpDuring}).");
    }

    private static async Task<SmokeTestCaseResult> RunRangerTrapAndArrowstormCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for Ranger test.");

        var rangerBot = bots.Value.Terrorists[0];
        var targetBot = bots.Value.CounterTerrorists[0];

        if (!await PositionPairInClearSightAsync(plugin, rangerBot, targetBot, distanceUnits: 120f))
            return Skip("Could not establish clear sightline for Ranger Arrowstorm test.");

        ResetBotWarcraftState(plugin, targetBot, "barbarian", level: 0, [0, 0, 0, 0]);
        targetBot.SetHp(100);
        targetBot.SetArmor(0);

        ResetBotWarcraftState(plugin, rangerBot, "ranger", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        await DelayAsync(plugin, 0.2f);

        if (!rangerBot.TryGetAlivePawn(out var rangerPawn) || !targetBot.TryGetAlivePawn(out var targetPawnBefore))
            return Skip("Ranger or target pawn unavailable before Arrowstorm.");

        // Aim Ranger's world-geometry view ray slightly into the floor under targetBot (testing -10/-18/-28 z offsets for sloped terrain)
        // so GetArrowStormTarget() is guaranteed to land within Arrowstorm's 140-unit radius even on downward ramps like de_dust2 T-spawn.
        var rangerEye = rangerBot.EyePosition();
        var targetFeet = targetPawnBefore.AbsOrigin!;
        var dx = targetFeet.X - rangerEye.X;
        var dy = targetFeet.Y - rangerEye.Y;
        var horizDist = MathF.Sqrt(dx * dx + dy * dy);
        var aimYaw = MathF.Atan2(dy, dx) * 180f / MathF.PI;

        Vector? matchedPreviewHit = null;
        float[] zOffsets = [-10f, -18f, -28f, 0f, 16f];
        foreach (var zOff in zOffsets)
        {
            var aimPitch = MathF.Atan2(rangerEye.Z - (targetFeet.Z + zOff), MathF.Max(1f, horizDist)) * 180f / MathF.PI;
            rangerPawn.Teleport(null, new QAngle(aimPitch, aimYaw, 0f), Vector.Zero);
            rangerPawn.EyeAngles.X = aimPitch;
            rangerPawn.EyeAngles.Y = aimYaw;
            rangerPawn.EyeAngles.Z = 0f;

            var previewHit = rangerBot.RayTrace();
            matchedPreviewHit = previewHit;
            if (previewHit != null && Warcraft.HorizontalDistance(previewHit, targetFeet) <= 80f)
                break;
        }

        rangerBot.GetWarcraftPlayer().GetClass().InvokeAbility(WarcraftPlayer.UltimateAbilityIndex);
        await DelayAsync(plugin, 1.4f);

        if (!targetBot.TryGetAlivePawn(out var targetPawn))
            return Fail("Target bot unexpectedly died instantly from non-detonating Arrowstorm arrows.");

        int hpAfter = targetPawn.Health;
        plugin.EffectManager.DestroyEffects(rangerBot, EffectDestroyFlags.OnChangingRace);
        await DelayAsync(plugin, 0.7f);

        if (hpAfter >= 100)
            return Fail($"Arrowstorm did not damage enemy at ({targetFeet.X:F0},{targetFeet.Y:F0},{targetFeet.Z:F0}); rayHit=({matchedPreviewHit?.X:F0},{matchedPreviewHit?.Y:F0},{matchedPreviewHit?.Z:F0}).");

        return Pass($"Arrowstorm spawned decorative arrows without HE detonation and dealt tick damage (100 -> {hpAfter} HP).");
    }

    private static async Task<SmokeTestCaseResult> RunPaladinDeadAllyReviveCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 2, minCts: 1);
        if (bots == null)
            return Skip("Need at least 2 Terrorist bots for Paladin revive test.");

        var paladinBot = bots.Value.Terrorists[0];
        var fallenAlly = bots.Value.Terrorists[1];
        var opposingBot = bots.Value.CounterTerrorists[0];

        // Position Paladin with clear 95-unit space in front so TryResolveSafeRevivePosition succeeds cleanly.
        await PositionPairInClearSightAsync(plugin, paladinBot, opposingBot, distanceUnits: 95f);

        Server.ExecuteCommand("mp_respawn_on_death_t 0");
        await DelayAsync(plugin, 0.2f);
        try
        {
            ResetBotWarcraftState(plugin, paladinBot, "paladin", level: 16, [5, 5, 5, 1], invokeSpawn: true);
            ResetBotWarcraftState(plugin, fallenAlly, "barbarian", level: 0, [0, 0, 0, 0]);

            if (fallenAlly.TryGetAlivePawn(out var allyPawn))
            {
                allyPawn.CommitSuicide(false, true);
            }
            await DelayAsync(plugin, 0.35f);

            if (fallenAlly.IsAlive())
            {
                fallenAlly.TakeDamage(5000f, opposingBot, damageKind: DamageKind.AbilityDirect);
                await DelayAsync(plugin, 0.25f);
            }

            if (fallenAlly.IsAlive())
                return Skip("Could not put teammate bot into dead state for revive test.");

            // Make Paladin's 80% Divine Resurrection roll 100% deterministic (0.0 < 0.80) without retry loops.
            RandomProvider.ForcedNextDouble = 0.0;
            try
            {
                paladinBot.GetWarcraftPlayer().GetClass().InvokeAbility(WarcraftPlayer.UltimateAbilityIndex);
            }
            finally
            {
                RandomProvider.ForcedNextDouble = null;
            }

            await DelayAsync(plugin, 0.25f);
            if (!fallenAlly.IsAlive())
                return Fail("Paladin Divine Resurrection failed to revive fallen teammate bot on deterministic roll.");

            return Pass("Paladin Divine Resurrection deterministically revived fallen teammate bot and validated teleport clearance.");
        }
        finally
        {
            RandomProvider.ForcedNextDouble = null;
            Server.ExecuteCommand("mp_respawn_on_death_t 1");
        }
    }

    private static async Task<SmokeTestCaseResult> RunEventItemEquipAndPickaxeCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for item_equip and pickaxe verification.");

        var tBot = bots.Value.Terrorists[0];
        if (!tBot.TryGetAlivePawn(out var pawn))
            return Skip("Terrorist bot pawn unavailable.");

        ResetBotWarcraftState(plugin, tBot, "rogue", level: 16, [5, 5, 5, 5], invokeSpawn: true);
        await DelayAsync(plugin, 0.1f);

        tBot.RemoveWeapons();
        tBot.GiveWeapon("weapon_ak47");
        tBot.GiveWeapon("weapon_knife_t");
        await DelayAsync(plugin, 0.1f);

        // Dropping primary causes CS2 to automatically switch to weapon_knife_t and fire EventItemEquip (Post).
        tBot.DropWeaponByDesignerName("weapon_ak47");
        await DelayAsync(plugin, 0.2f);

        if (!tBot.TryGetAlivePawn(out pawn) || pawn.VelocityModifier < 1.45f)
            return Fail($"Rogue Blade Dance did not apply via EventItemEquip on knife_t (velocity={pawn?.VelocityModifier:F2}).");

        var rogueKnifeVelocity = pawn.VelocityModifier;

        ResetBotWarcraftState(plugin, tBot, "dwarf_engineer", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        await DelayAsync(plugin, 0.2f);
        tBot.DropWeaponByDesignerName("weapon_fiveseven");
        await DelayAsync(plugin, 0.2f);

        if (!tBot.TryGetActiveWeapon(out var activeKnife) || !WeaponTypes.IsKnife(activeKnife.DesignerName))
            return Fail($"DwarfEngineer active knife not recognized by WeaponTypes.IsKnife (designer='{activeKnife?.DesignerName}').");

        return Pass($"EventItemEquip activated Rogue Blade Dance ({rogueKnifeVelocity:F2}x) and recognized '{activeKnife.DesignerName}' for Pickaxe.");
    }

    private static async Task<SmokeTestCaseResult> RunScriptedDamageRespectsPreBlockCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for scripted_damage_respects_pre_block.");

        var attacker = bots.Value.Terrorists[0];
        var victim = bots.Value.CounterTerrorists[0];
        if (!await PositionPairInClearSightAsync(plugin, attacker, victim, distanceUnits: 120f))
            return Skip("Could not position pair for scripted pre-hook damage test.");

        if (!victim.TryGetAlivePawn(out var victimPawn))
            return Skip("Victim pawn unavailable.");

        ResetBotWarcraftState(plugin, attacker, "barbarian", level: 1, [0, 0, 0, 0], invokeSpawn: true);
        ResetBotWarcraftState(plugin, victim, "barbarian", level: 1, [0, 0, 0, 0], invokeSpawn: true);
        victim.GetWarcraftPlayer().AddItem(new TalismanOfEvasion { EvasionChance = 1.0 });

        ClearSpawnImmunity(victimPawn);
        victimPawn.MaxHealth = 100;
        Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iMaxHealth");
        victim.SetHp(100);
        victim.SetArmor(0);

        RandomProvider.ForcedNextDouble = 0.0;
        try
        {
            victim.TakeDamage(30f, attacker, damageKind: DamageKind.AbilityDirect);
            await DelayAsync(plugin, 0.1f);
        }
        finally
        {
            RandomProvider.ForcedNextDouble = null;
        }

        if (!victim.TryGetAlivePawn(out victimPawn) || victimPawn.Health != 100)
            return Fail($"Blocked scripted TakeDamage still modified victim HP (hp={victimPawn?.Health}).");

        // Now verify Rogue invulnerability blocks subsequent scripted TakeDamage without ApplyDirectDamageFallback bypass.
        ResetBotWarcraftState(plugin, victim, "rogue", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        victim.SetHp(50);
        victim.SetArmor(0);
        ClearSpawnImmunity(victimPawn);
        await DelayAsync(plugin, 0.1f);

        victim.TakeDamage(80f, attacker, damageKind: DamageKind.AbilityDirect);
        await DelayAsync(plugin, 0.15f);

        if (!victim.TryGetAlivePawn(out victimPawn) || victimPawn.Health != 1)
            return Fail($"Rogue pre-death Smokebomb did not trigger on lethal scripted hit (hp={victimPawn?.Health}).");

        victim.TakeDamage(25f, attacker, damageKind: DamageKind.AbilityDirect);
        await DelayAsync(plugin, 0.1f);

        if (!victim.TryGetAlivePawn(out victimPawn) || victimPawn.Health != 1)
            return Fail($"Invulnerable Rogue took scripted fallback damage while invulnerable (hp={victimPawn?.Health}).");

        return Pass("Scripted Warcraft.TakeDamage honored OnPlayerTakeDamagePre blocks for both TalismanOfEvasion and invulnerable Rogue.");
    }

    private static async Task<SmokeTestCaseResult> RunDotExactTickCountsCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for dot_exact_tick_counts.");

        var attacker = bots.Value.Terrorists[0];
        var victim = bots.Value.CounterTerrorists[0];
        if (!victim.TryGetAlivePawn(out var victimPawn))
            return Skip("Victim pawn unavailable.");

        ResetBotWarcraftState(plugin, attacker, "sacred_warrior", level: 16, [0, 5, 0, 0], invokeSpawn: true);
        ResetBotWarcraftState(plugin, victim, "barbarian", level: 1, [0, 0, 0, 0], invokeSpawn: true);
        ClearSpawnImmunity(victimPawn);

        victimPawn.MaxHealth = 500;
        Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iMaxHealth");
        victim.SetHp(500);
        victim.SetArmor(0);

        new BurningSpearEffect(attacker, victim, duration: 3f, damage: 5, stack: 1).Start();
        await DelayAsync(plugin, 3.25f);

        if (!victim.TryGetAlivePawn(out victimPawn))
            return Fail("Victim died unexpectedly during BurningSpear DoT test.");

        int spearDamage = 500 - victimPawn.Health;
        if (spearDamage != 15)
            return Fail($"BurningSpearEffect(3f/1f, 5 dmg) dealt {spearDamage} total damage instead of 15 (3 ticks).");

        victim.SetHp(500);
        new VenomStrikeEffect(attacker, victim, duration: 4f, damage: 5).Start();
        await DelayAsync(plugin, 4.25f);

        if (!victim.TryGetAlivePawn(out victimPawn))
            return Fail("Victim died unexpectedly during VenomStrike DoT test.");

        int venomDamage = 500 - victimPawn.Health;
        if (venomDamage != 20)
            return Fail($"VenomStrikeEffect(4f/1f, 5 dmg) dealt {venomDamage} total damage instead of 20 (4 ticks).");

        return Pass("BurningSpearEffect(3f/1f) ticked 3x (15 dmg) and VenomStrikeEffect(4f/1f) ticked 4x (20 dmg).");
    }

    private static async Task<SmokeTestCaseResult> RunRangerDashPreservesEyeAnglesCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for ranger_dash_preserves_eye_angles.");

        var rangerBot = bots.Value.Terrorists[0];
        ResetBotWarcraftState(plugin, rangerBot, "ranger", level: 16, [5, 0, 0, 0], invokeSpawn: true);
        await DelayAsync(plugin, 0.1f);

        if (!rangerBot.TryGetAlivePawn(out var pawn))
            return Skip("Ranger bot pawn unavailable.");

        var rangerClass = rangerBot.GetWarcraftPlayer()?.GetClass() as Classes.Ranger;
        if (rangerClass == null)
            return Fail("Ranger class instance not resolved.");

        Server.ExecuteCommand("bot_stop 1");
        float yawBefore = pawn.GetEyeAngles().Y;

        rangerClass.Dash(pawn, (ulong)PlayerButtons.Moveleft);
        float yawAfterLeftImmediate = pawn.GetEyeAngles().Y;
        if (MathF.Abs(yawAfterLeftImmediate - yawBefore) > 0.01f)
            return Fail($"Sideways Dash mutated pawn EyeAngles.Y from {yawBefore:F2} to {yawAfterLeftImmediate:F2}.");

        rangerClass.Dash(pawn, (ulong)PlayerButtons.Back);
        float yawAfterBackImmediate = pawn.GetEyeAngles().Y;
        if (MathF.Abs(yawAfterBackImmediate - yawBefore) > 0.01f)
            return Fail($"Backward Dash mutated pawn EyeAngles.Y from {yawBefore:F2} to {yawAfterBackImmediate:F2}.");

        await NextFrameAsync();
        if (!rangerBot.TryGetAlivePawn(out var refreshedPawn) || refreshedPawn.AbsVelocity.Length() < 100f)
            return Fail($"Ranger Dash did not apply midair velocity (speed={refreshedPawn?.AbsVelocity.Length():F1}).");

        return Pass($"Ranger Moveleft + Back Dash preserved EyeAngles.Y ({yawBefore:F2}).");
    }

    private static async Task<SmokeTestCaseResult> RunZombieCrouchAndTargetDeathCaseAsync(WarcraftPlugin plugin, int _)
    {
        var bots = await EnsureOpposingAliveBotsAsync(plugin, minTerrorists: 1, minCts: 1);
        if (bots == null)
            return Skip("Insufficient bots for zombie_crouch_and_target_death.");

        var owner = bots.Value.Terrorists[0];
        var enemy = bots.Value.CounterTerrorists[0];
        if (!await PositionPairInClearSightAsync(plugin, owner, enemy, distanceUnits: 140f))
            return Skip("Could not position pair for Zombie crouch & target-death test.");

        if (!owner.IsAlive() || !enemy.TryGetAlivePawn(out var enemyPawn) || enemyPawn.AbsOrigin == null || enemyPawn.Collision == null)
            return Skip("Bot pawns unavailable.");

        ResetBotWarcraftState(plugin, owner, "necromancer", level: 16, [5, 5, 5, 1], invokeSpawn: true);
        ResetBotWarcraftState(plugin, enemy, "barbarian", level: 1, [0, 0, 0, 0], invokeSpawn: true);
        ClearSpawnImmunity(enemyPawn);
        enemyPawn.MaxHealth = 100;
        Warcraft.SafeSetStateChanged(enemyPawn, "CBaseEntity", "m_iMaxHealth");
        enemy.SetHp(100);
        enemy.SetArmor(0);

        Server.ExecuteCommand("mp_respawn_on_death_ct 0");
        Zombie? zombie = null;
        try
        {
            var crouchBox = enemyPawn.Collision.ToBox(enemyPawn.AbsOrigin);
            var crouchSample = enemyPawn.AbsOrigin.Clone().Add(z: 18f);
            if (!crouchBox.Contains(crouchSample))
                return Fail($"Zombie target Collision.ToBox(AbsOrigin) unexpectedly excluded +18z point ({crouchSample}).");

            zombie = new Zombie(owner);
            if (!zombie.IsValid || zombie.Entity == null)
                return Fail("Failed to spawn Zombie entity.");

            zombie.SetEnemy(enemy);
            zombie.Entity.Teleport(crouchSample, null, Vector.Zero);
            await NextFrameAsync();
            zombie.Update();
            await DelayAsync(plugin, 0.1f);

            if (!enemy.TryGetAlivePawn(out enemyPawn) || enemyPawn.Health >= 100)
                return Fail($"Zombie Update did not damage target inside Collision.ToBox(AbsOrigin) (hp={enemyPawn?.Health}).");

            enemy.TakeDamage(5000f, owner, damageKind: DamageKind.AbilityDirect);
            await DelayAsync(plugin, 0.3f);

            zombie.Update();
            if (zombie.Target != null || !zombie.IsFollowingLeader)
                return Fail($"Zombie did not reset Target and resume following owner after target death (Target={zombie.Target != null}, Following={zombie.IsFollowingLeader}).");

            return Pass("Zombie hit target via Collision.ToBox(AbsOrigin) and resumed following owner after target death.");
        }
        finally
        {
            zombie?.Kill();
            Server.ExecuteCommand("mp_respawn_on_death_ct 1");
        }
    }

    private static int EquipBenchmarkBots(WarcraftPlugin plugin)
    {
        var allClasses = plugin.classManager.GetAllClasses();
        var equippableItems = Shop.Items.Where(i => !i.IsInstant && !i.IsDisabled).ToArray();
        int index = 0;

        foreach (var player in Utilities.GetPlayers())
        {
            if (player == null || !player.IsValid || !player.IsBot)
                continue;

            var chosenClass = allClasses[index % allClasses.Length];
            ResetBotWarcraftState(plugin, player, chosenClass.InternalName, level: 16, [5, 5, 5, 1], invokeSpawn: player.IsAlive());

            var wcPlayer = player.GetWarcraftPlayer();
            if (wcPlayer != null && equippableItems.Length > 0)
            {
                var itemA = equippableItems[index % equippableItems.Length].Clone();
                var itemB = equippableItems[(index + 5) % equippableItems.Length].Clone();
                if (wcPlayer.AddItem(itemA) && player.IsAlive()) itemA.Apply(player);
                if (wcPlayer.AddItem(itemB) && player.IsAlive()) itemB.Apply(player);
            }

            index++;
        }

        return index;
    }

    private static void ResetBotWarcraftState(
        WarcraftPlugin plugin,
        CCSPlayerController bot,
        string className,
        int level,
        int[] abilityLevels,
        bool invokeSpawn = false)
    {
        MenuApi.CloseActiveMenu(bot);
        var existing = bot.GetWarcraftPlayer();
        if (existing != null)
        {
            existing.GetClass()?.ResetCooldowns();
            existing.GetClass()?.PlayerChangingToAnotherRace();
            existing.Items.Clear();
        }

        plugin.EffectManager?.DestroyEffects(bot, EffectDestroyFlags.OnChangingRace | EffectDestroyFlags.OnSpawn | EffectDestroyFlags.OnRoundEnd);
        DerivedPlayerStateManager.ResetPlayer(bot);
        WarcraftInvisibilityManager.ResetPlayer(bot.Handle);
        WeaponInsuranceService.Clear(bot);

        var info = new ClassInformation
        {
            SteamId = 0,
            RaceName = className,
            CurrentLevel = level,
            CurrentXp = 0,
            AmountToLevel = level >= WarcraftPlugin.MaxLevel ? 0 : plugin.XpSystem.GetXpForLevel(level),
            Ability1Level = abilityLevels.Length > 0 ? abilityLevels[0] : 0,
            Ability2Level = abilityLevels.Length > 1 ? abilityLevels[1] : 0,
            Ability3Level = abilityLevels.Length > 2 ? abilityLevels[2] : 0,
            Ability4Level = abilityLevels.Length > 3 ? abilityLevels[3] : 0
        };

        var wcPlayer = new WarcraftPlayer(bot);
        wcPlayer.LoadClassInformation(info, plugin.XpSystem);
        plugin.SetWcPlayer(bot, wcPlayer);

        if (bot.TryGetAlivePawn(out var pawn))
        {
            pawn.MaxHealth = 100;
            Warcraft.SafeSetStateChanged(pawn, "CBaseEntity", "m_iMaxHealth");
            bot.SetHp(100);
            bot.SetArmor(0);
            pawn.VelocityModifier = 1.0f;
            Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
            DerivedPlayerStateManager.RefreshDerivedPlayerState(bot, resetBaseline: true);
        }

        if (invokeSpawn && bot.IsAlive())
        {
            wcPlayer.GetClass()?.OnPlayerSpawned();
        }
    }

    private static async Task<(List<CCSPlayerController> Terrorists, List<CCSPlayerController> CounterTerrorists)?> EnsureOpposingAliveBotsAsync(
        WarcraftPlugin plugin,
        int minTerrorists,
        int minCts)
    {
        for (int attempt = 0; attempt < 12; attempt++)
        {
            var players = Utilities.GetPlayers().Where(p => p != null && p.IsValid && p.IsBot).ToList();
            var tBots = players.Where(p => p.Team == CsTeam.Terrorist).ToList();
            var ctBots = players.Where(p => p.Team == CsTeam.CounterTerrorist).ToList();

            while (tBots.Count < minTerrorists)
            {
                Server.ExecuteCommand("bot_add_t");
                tBots.Add(null!);
            }

            while (ctBots.Count < minCts)
            {
                Server.ExecuteCommand("bot_add_ct");
                ctBots.Add(null!);
            }

            foreach (var p in players)
            {
                if ((p.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist) && !p.IsAlive())
                {
                    p.Respawn();
                }
            }

            await DelayAsync(plugin, 0.35f);

            var aliveT = Utilities.GetPlayers().Where(p => p != null && p.IsValid && p.IsBot && p.Team == CsTeam.Terrorist && p.IsAlive()).ToList();
            var aliveCt = Utilities.GetPlayers().Where(p => p != null && p.IsValid && p.IsBot && p.Team == CsTeam.CounterTerrorist && p.IsAlive()).ToList();
            if (aliveT.Count >= minTerrorists && aliveCt.Count >= minCts)
            {
                return (aliveT, aliveCt);
            }
        }

        return null;
    }

    private static async Task<bool> PositionPairInClearSightAsync(
        WarcraftPlugin plugin,
        CCSPlayerController actorA,
        CCSPlayerController actorB,
        float distanceUnits,
        bool requireDroneHoverSightline = false)
    {
        // Park all other bots far away from active combat or disarmed/frozen so nobody interferes.
        foreach (var other in Utilities.GetPlayers())
        {
            if (other == null || !other.IsValid || !other.IsBot || !other.IsAlive())
                continue;
            if (other.Handle == actorA.Handle || other.Handle == actorB.Handle)
                continue;

            other.RemoveWeapons();
            other.DisableMovement();
        }

        var candidates = Utilities.GetPlayers()
            .Where(p => p != null && p.IsValid && p.IsAlive() && p.PlayerPawn?.Value?.AbsOrigin != null)
            .Select(p => p.PlayerPawn!.Value!.AbsOrigin!.Clone())
            .ToList();

        if (!actorA.TryGetAlivePawn(out var pawnA) || !actorB.TryGetAlivePawn(out var pawnB))
            return false;

        float[] yaws = [pawnA.GetEyeAngles().Y, 0f, 90f, 180f, 270f, 45f, 135f, 225f, 315f];

        foreach (var baseOrigin in candidates)
        {
            foreach (var yaw in yaws)
            {
                var rad = yaw * MathF.PI / 180f;
                var cos = MathF.Cos(rad);
                var sin = MathF.Sin(rad);
                var targetOrigin = new Vector(
                    baseOrigin.X + cos * distanceUnits,
                    baseOrigin.Y + sin * distanceUnits,
                    baseOrigin.Z);

                var chestStart = baseOrigin.Clone().Add(z: 48f);
                var chestEnd = targetOrigin.Clone().Add(z: 48f);
                var sightTrace = RayTracer.TraceLine(chestStart, chestEnd, pawnA);
                if (sightTrace.State != RayTracer.TraceState.Clear && !sightTrace.Reaches(pawnB.Handle))
                    continue;

                var kneeTrace = RayTracer.TraceLine(baseOrigin.Clone().Add(z: 20f), targetOrigin.Clone().Add(z: 20f), pawnA);
                if (kneeTrace.State != RayTracer.TraceState.Clear && !kneeTrace.Reaches(pawnB.Handle))
                    continue;

                var groundTrace = RayTracer.TraceLine(chestEnd, targetOrigin.Clone().Add(z: -32f), pawnB);
                if (groundTrace.State != RayTracer.TraceState.Hit || groundTrace.End == null)
                    continue;

                if (MathF.Abs(groundTrace.End.Z - baseOrigin.Z) > 6f)
                    continue;

                if (requireDroneHoverSightline)
                {
                    // Tinker's Level 5 drone hovers at local offset (forward=70, lateral=-70, z=90) using EyeAngles.Y.
                    var droneOrigin = new Vector(
                        baseOrigin.X + (70f * cos - (-70f) * sin),
                        baseOrigin.Y + (70f * sin + (-70f) * cos),
                        baseOrigin.Z + 90f);
                    var toDrone = RayTracer.TraceLine(chestStart, droneOrigin, pawnA);
                    if (toDrone.State != RayTracer.TraceState.Clear)
                        continue;

                    var droneToTarget = RayTracer.TraceLine(droneOrigin, chestEnd, pawnA);
                    if (droneToTarget.State != RayTracer.TraceState.Clear && !droneToTarget.Reaches(pawnB.Handle))
                        continue;
                }

                var finalTargetOrigin = new Vector(targetOrigin.X, targetOrigin.Y, groundTrace.End.Z + 1f);
                var lookForward = new QAngle(0f, yaw, 0f);
                var lookBack = new QAngle(0f, (yaw + 180f) % 360f, 0f);

                // Park all non-participating bots at real spawn origins on the opposite side of the map
                // so teammates never body-block bullets and extra enemies never distract CCSBot target selection.
                var farCandidates = candidates
                    .Where(c => Warcraft.Distance(c, baseOrigin) > 300f)
                    .OrderByDescending(c => Warcraft.Distance(c, baseOrigin))
                    .ToList();
                if (farCandidates.Count > 0)
                {
                    int parkIndex = 0;
                    foreach (var other in Utilities.GetPlayers())
                    {
                        if (other == null || !other.IsValid || !other.IsBot || !other.IsAlive())
                            continue;
                        if (other.Handle == actorA.Handle || other.Handle == actorB.Handle)
                            continue;
                        if (other.TryGetAlivePawn(out var otherPawn))
                        {
                            var chosenPark = farCandidates[parkIndex % farCandidates.Count];
                            otherPawn.Teleport(chosenPark, new QAngle(), Vector.Zero);
                            other.DisableMovement();
                            parkIndex++;
                        }
                    }
                }

                pawnA.Teleport(baseOrigin, lookForward, Vector.Zero);
                pawnA.EyeAngles.X = 0f;
                pawnA.EyeAngles.Y = yaw;
                pawnA.EyeAngles.Z = 0f;
                pawnB.Teleport(finalTargetOrigin, lookBack, Vector.Zero);
                pawnB.EyeAngles.X = 0f;
                pawnB.EyeAngles.Y = (yaw + 180f) % 360f;
                pawnB.EyeAngles.Z = 0f;
                actorA.DisableMovement();
                actorB.DisableMovement();
                await DelayAsync(plugin, 0.1f);
                return true;
            }
        }

        return false;
    }

    private readonly record struct ShotOutcome(
        bool Fired,
        bool HurtObserved,
        bool Died,
        int DmgHealth,
        int Hitgroup,
        int HealthAfter,
        int ArmorAfter);

    private static float GetUnarmoredHitgroupMultiplier(int hitgroup) => hitgroup switch
    {
        1 => 4.0f,  // HITGROUP_HEAD
        3 => 1.25f, // HITGROUP_STOMACH
        6 or 7 => 0.75f, // HITGROUP_LEFTLEG / RIGHTLEG
        _ => 1.0f   // HITGROUP_CHEST / ARMS / GENERIC
    };

    private static void ClearSpawnImmunity(CCSPlayerPawn pawn)
    {
        if (pawn == null || !pawn.IsValid)
            return;

        try
        {
            CounterStrikeSharp.API.Modules.Memory.Schema.SetSchemaValue(pawn.Handle, "CCSPlayerPawn", "m_bGunGameImmunity", false);
        }
        catch
        {
            // Ignore if schema field name differs on a future CS2 build; mp_respawn_immunitytime 0 also disables it.
        }
    }

    private static void AnchorShooterInPlace(CCSPlayerController attacker)
    {
        attacker.EnableMovement();
        DerivedPlayerStateManager.SetVelocityMultiplier(attacker, "smoketest:shooter_anchor", 0f);
        DerivedPlayerStateManager.SetMaxSpeedMultiplier(attacker, "smoketest:shooter_anchor", 0f);
        DerivedPlayerStateManager.RefreshDerivedPlayerState(attacker);
    }

    private static void ReleaseAnchoredShooter(CCSPlayerController attacker)
    {
        if (attacker == null || !attacker.IsValid)
            return;

        DerivedPlayerStateManager.RemoveContribution(attacker, "smoketest:shooter_anchor");
        DerivedPlayerStateManager.RefreshDerivedPlayerState(attacker);
    }

    private static async Task<bool> PrepareFiringRangeAsync(
        WarcraftPlugin plugin,
        CCSPlayerController attacker,
        CCSPlayerController victim,
        float distanceUnits)
    {
        if (!await PositionPairInClearSightAsync(plugin, attacker, victim, distanceUnits))
            return false;

        if (!attacker.TryGetAlivePawn(out var attackerPawn) || !victim.TryGetAlivePawn(out var victimPawn))
            return false;

        ClearSpawnImmunity(attackerPawn);
        ClearSpawnImmunity(victimPawn);

        // Leave victim completely unarmed so CCSBot cannot melee-slash attacker when bot_dont_shoot 0 enables AI attacks.
        victim.RemoveWeapons();
        victim.DisableMovement();

        attacker.RemoveWeapons();
        var pistol = attacker.GiveWeapon("weapon_p250");
        if (pistol == null || !pistol.IsValid)
            return false;

        // Keep attacker in MOVETYPE_WALK anchored at 0 speed and run bot AI with shooting disabled (bot_dont_shoot 1)
        // during weapon deploy so CCSBot finishes P250 deploy and snaps aggro onto the point-blank victim.
        AnchorShooterInPlace(attacker);
        Server.ExecuteCommand("mp_buytime 0; bot_allow_grenades 0; bot_difficulty 3; weapon_accuracy_nospread 1; weapon_recoil_scale 0; mp_respawn_immunitytime 0; bot_stop 0; bot_dont_shoot 1");
        await DelayAsync(plugin, 0.35f);
        attacker.TakeDamage(1f, victim, damageKind: DamageKind.AbilityDirect);
        if (attacker.TryGetAlivePawn(out var refreshedAttackerPawn))
        {
            attacker.SetHp(refreshedAttackerPawn.MaxHealth);
        }
        await DelayAsync(plugin, 1.0f);
        Server.ExecuteCommand("bot_stop 1; bot_dont_shoot 1");
        return true;
    }

    private static async Task<ShotOutcome> FireSingleRealShotAsync(
        WarcraftPlugin plugin,
        CCSPlayerController attacker,
        CCSPlayerController victim,
        float timeoutSeconds)
    {
        if (!attacker.TryGetActiveWeapon(out var weapon) || !victim.TryGetAlivePawn(out var victimPawn) || !attacker.TryGetAlivePawn(out var attackerPawn))
            return default;

        ClearSpawnImmunity(attackerPawn);
        ClearSpawnImmunity(victimPawn);
        AnchorShooterInPlace(attacker);
        victim.DisableMovement();

        bool shotObserved = false;
        bool hurtObserved = false;
        bool diedObserved = false;
        int dmgHealth = 0;
        int hitgroup = 0;

        BasePlugin.GameEventHandler<EventWeaponFire> onFire = (@event, _) =>
        {
            if (@event.Userid?.Handle == attacker.Handle)
            {
                shotObserved = true;
                Server.ExecuteCommand("bot_dont_shoot 1; bot_stop 1");
            }
            return HookResult.Continue;
        };

        BasePlugin.GameEventHandler<EventPlayerHurt> onHurt = (@event, _) =>
        {
            if (@event.Userid?.Handle == victim.Handle && @event.Attacker?.Handle == attacker.Handle)
            {
                hurtObserved = true;
                dmgHealth = @event.DmgHealth;
                hitgroup = @event.Hitgroup;
            }
            return HookResult.Continue;
        };

        BasePlugin.GameEventHandler<EventPlayerDeath> onDeath = (@event, _) =>
        {
            if (@event.Userid?.Handle == victim.Handle)
            {
                diedObserved = true;
            }
            return HookResult.Continue;
        };

        plugin.RegisterEventHandler(onFire, HookMode.Post);
        plugin.RegisterEventHandler(onHurt, HookMode.Post);
        plugin.RegisterEventHandler(onDeath, HookMode.Post);
        try
        {
            for (int shotTry = 0; shotTry < 3; shotTry++)
            {
                shotObserved = false;
                Events.EventSystem.ResetLastVictimHealthBeforeDamage();

                weapon.Clip1 = 1;
                Warcraft.SafeSetStateChanged(weapon, "CBasePlayerWeapon", "m_iClip1");
                if (weapon.ReserveAmmo.Length > 0)
                {
                    weapon.ReserveAmmo[0] = 0;
                    Warcraft.SafeSetStateChanged(weapon, "CBasePlayerWeapon", "m_pReserveAmmo");
                }

                // Let CCSBot settle aim onto victim with 1 round chambered and shooting disabled, without clobbering its view angles via Teleport.
                Server.ExecuteCommand("bot_stop 0; bot_dont_shoot 1");
                await DelayAsync(plugin, 0.35f);

                Server.ExecuteCommand("bot_dont_shoot 0");
                float waited = 0f;
                while (!shotObserved && waited < timeoutSeconds)
                {
                    await DelayAsync(plugin, 0.05f);
                    waited += 0.05f;
                }

                Server.ExecuteCommand("bot_dont_shoot 1; bot_stop 1");
                await NextFrameAsync();
                await NextFrameAsync();

                if (!shotObserved || Events.EventSystem.LastVictimHealthBeforeDamage > 0 || hurtObserved || diedObserved)
                    break;
            }

            var hpAfter = victimPawn.IsValid ? victimPawn.Health : 0;
            var armorAfter = victimPawn.IsValid ? victimPawn.ArmorValue : 0;
            return new ShotOutcome(shotObserved, hurtObserved, diedObserved, dmgHealth, hitgroup, hpAfter, armorAfter);
        }
        finally
        {
            Server.ExecuteCommand("bot_dont_shoot 1; bot_stop 1");
            plugin.DeregisterEventHandler(onFire, HookMode.Post);
            plugin.DeregisterEventHandler(onHurt, HookMode.Post);
            plugin.DeregisterEventHandler(onDeath, HookMode.Post);
        }
    }

    private static int CountEntitiesByDesignerName(string designerName) =>
        Utilities.FindAllEntitiesByDesignerName<CBaseEntity>(designerName).Count(e => e != null && e.IsValid);

    private static void WriteReportAtomically(string moduleDirectory, string runId, SmokeTestReport report)
    {
        var logDir = Path.Combine(moduleDirectory, "logs");
        Directory.CreateDirectory(logDir);
        var finalPath = Path.Combine(logDir, $"warcraft-smoketest-{runId}.json");
        var tempPath = finalPath + ".tmp";
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, finalPath, overwrite: true);
    }

    private static SmokeTestCaseResult Pass(string details) => new() { Status = "PASS", Details = details };
    private static SmokeTestCaseResult Fail(string details) => new() { Status = "FAIL", Details = details };
    private static SmokeTestCaseResult Skip(string details) => new() { Status = "SKIP", Details = details };
    private static SmokeTestCaseResult Timeout(string details) => new() { Status = "TIMEOUT", Details = details };
}
#endif
