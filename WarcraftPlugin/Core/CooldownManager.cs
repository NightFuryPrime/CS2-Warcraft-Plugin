using CounterStrikeSharp.API.Modules.Timers;
using System.Collections.Generic;
using System.Linq;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Core
{
    internal class CooldownManager : System.IDisposable
    {
        private readonly float _tickRate = 0.25f;
        private readonly HashSet<WarcraftPlayer> _playersOnCooldown = [];
        private readonly List<WarcraftPlayer> _cooldownScratch = [];
        private Timer _timer;

        internal void Initialize()
        {
            _timer?.Kill();
            _timer = WarcraftPlugin.Instance.AddTimer(_tickRate, CooldownTick, TimerFlags.REPEAT);
        }

        private void RegisterPlayer(WarcraftPlayer player)
        {
            if (player != null)
            {
                _playersOnCooldown.Add(player);
            }
        }

        private void UnregisterPlayer(WarcraftPlayer player)
        {
            if (player != null)
            {
                _playersOnCooldown.Remove(player);
            }
        }

        private void CooldownTick()
        {
            if (_playersOnCooldown.Count == 0)
                return;

            _cooldownScratch.Clear();
            _cooldownScratch.AddRange(_playersOnCooldown);

            foreach (var wcPlayer in _cooldownScratch)
            {
                var player = wcPlayer?.GetPlayer();
                if (player == null || !player.IsValid)
                {
                    _playersOnCooldown.Remove(wcPlayer);
                    continue;
                }

                bool hasCooldown = false;

                for (int i = 0; i < wcPlayer.AbilityCooldowns.Count; i++)
                {
                    if (wcPlayer.AbilityCooldowns[i] <= 0) continue;

                    wcPlayer.AbilityCooldowns[i] -= _tickRate;

                    if (wcPlayer.AbilityCooldowns[i] <= 0)
                    {
                        PlayEffects(wcPlayer, i);
                    }
                    else
                    {
                        hasCooldown = true;
                    }
                }

                if (!hasCooldown)
                {
                    _playersOnCooldown.Remove(wcPlayer);
                }
            }
        }

        internal static bool IsAvailable(WarcraftPlayer player, int abilityIndex)
        {
            if (player == null || abilityIndex < 0 || abilityIndex >= player.AbilityCooldowns.Count)
                return false;

            return player.AbilityCooldowns[abilityIndex] <= 0;
        }

        internal static float Remaining(WarcraftPlayer player, int abilityIndex)
        {
            if (player == null || abilityIndex < 0 || abilityIndex >= player.AbilityCooldowns.Count)
                return 0f;

            return MathF.Max(0f, player.AbilityCooldowns[abilityIndex]);
        }

        internal static void StartCooldown(WarcraftPlayer player, int abilityIndex, float abilityCooldown)
        {
            if (player == null || abilityIndex < 0 || abilityIndex >= player.AbilityCooldowns.Count)
                return;

            player.AbilityCooldowns[abilityIndex] = abilityCooldown;
            WarcraftPlugin.Instance?.CooldownManager?.RegisterPlayer(player);
        }

        internal static void ResetCooldowns(WarcraftPlayer player)
        {
            if (player == null)
                return;

            for (int abilityIndex = 0; abilityIndex < player.AbilityCooldowns.Count; abilityIndex++)
            {
                player.AbilityCooldowns[abilityIndex] = 0;
            }

            WarcraftPlugin.Instance?.CooldownManager?.UnregisterPlayer(player);
        }

        internal static void Clear(WarcraftPlayer player)
        {
            if (player == null)
                return;

            WarcraftPlugin.Instance?.CooldownManager?.UnregisterPlayer(player);
        }

        private static void PlayEffects(WarcraftPlayer wcplayer, int abilityIndex)
        {
            var player = wcplayer?.GetPlayer();
            if (player == null || !player.IsValid)
            {
                WarcraftPlugin.Instance?.CooldownManager?.UnregisterPlayer(wcplayer);
                return;
            }

            var warcraftClass = wcplayer?.GetClass();
            var ability = warcraftClass?.GetAbility(abilityIndex);
            if (ability == null)
            {
                return;
            }

            player.PlayLocalSound("sounds/weapons/taser/taser_charge_ready.vsnd");
            player.PrintToCenter(WarcraftPlugin.Instance.Localizer["ability.ready", ability.DisplayName]);
        }

        public void Dispose()
        {
            _timer?.Kill();
            _timer = null;
            _playersOnCooldown.Clear();
            _cooldownScratch.Clear();
        }
    }
}
