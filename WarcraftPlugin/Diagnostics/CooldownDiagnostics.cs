using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using WarcraftPlugin.Core;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Diagnostics
{
    internal static class CooldownDiagnostics
    {
        internal static void Run(CCSPlayerController? invoker, Action<string>? reply = null)
        {
            var subject = invoker != null && invoker.IsValid
                ? invoker
                : PlayerCache.GetPlayers().FirstOrDefault(p => p != null && p.IsValid);

            if (subject == null)
            {
                const string skipMsg = "[CooldownTest] SKIP: No valid player or bot controller connected to host cooldown tick.";
                PersistentLogger.Warn(nameof(CooldownDiagnostics), skipMsg, mirrorConsole: true);
                reply?.Invoke(skipMsg);
                return;
            }

            var plugin = WarcraftPlugin.Instance;
            if (plugin == null)
                return;

            var results = new List<string>();

            var stubReset = CreateStubPlayer(subject);
            for (int i = 0; i < stubReset.AbilityCooldowns.Count; i++)
            {
                stubReset.AbilityCooldowns[i] = 5 + i;
            }
            CooldownManager.ResetCooldowns(stubReset);
            var resetSuccess = stubReset.AbilityCooldowns.All(v => Math.Abs(v) < 0.001f);
            results.Add($"Reset clears cooldown list: {(resetSuccess ? "PASS" : "FAIL")}");

            var stubTimers = CreateStubPlayer(subject);
            float[] durations = [0.35f, 0.6f, 0.85f];
            for (int i = 0; i < durations.Length; i++)
            {
                CooldownManager.StartCooldown(stubTimers, i, durations[i]);
            }

            const string startMsg = "[CooldownTest] Running asynchronous cooldown test...";
            reply?.Invoke(startMsg);
            if (invoker?.IsValid == true && !invoker.IsBot)
                invoker.PrintToChat($" {startMsg}");

            plugin.AddTimer(1.2f, () =>
            {
                var timersExpired = durations
                    .Select((_, index) => stubTimers.AbilityCooldowns[index] <= 0.01f)
                    .All(x => x);

                results.Add($"Multi-timer expiration: {(timersExpired ? "PASS" : "FAIL")}");
                CooldownManager.ResetCooldowns(stubTimers);

                foreach (var line in results)
                {
                    var formatted = $"[CooldownTest] {line}";
                    PersistentLogger.Info(nameof(CooldownDiagnostics), formatted, mirrorConsole: true);
                    Server.PrintToConsole(formatted);
                    if (invoker?.IsValid == true && !invoker.IsBot)
                    {
                        invoker.PrintToChat($" {formatted}");
                    }
                }
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        private static WarcraftPlayer CreateStubPlayer(CCSPlayerController controller)
        {
            return new WarcraftPlayer(controller);
        }
    }
}
