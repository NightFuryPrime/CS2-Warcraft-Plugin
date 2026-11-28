using CounterStrikeSharp.API.Core;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Helpers;
using System;
using System.Drawing;

namespace WarcraftPlugin.Items;

internal class OrbOfFrost : ShopItem
{
    protected override string Name => "Orb of Frost";
    protected override FormattableString Description => $"{SlowChance * 100}% chance to slow enemy on hit";
    internal override int Price { get; set; } = 3500;
    internal override Color Color { get; set; } = Color.FromArgb(255, 0, 191, 255); // DeepSkyBlue for frost/slow

    [Configurable]
    internal float SlowChance { get; set; } = 0.33f;
    [Configurable]
    internal float SlowModifier { get; set; } = 0.67f;
    [Configurable]
    internal float SlowDuration { get; set; } = 2.0f; // Duration in seconds

    internal override void Apply(CCSPlayerController player) { }

    internal override void OnPlayerHurtOther(EventPlayerHurtOther @event)
    {
        if (@event.DmgHealth <= 0) return;
        if (@event.Attacker == null || !@event.Attacker.IsAlive()) return;
        if (@event.Userid == null || !@event.Userid.IsAlive()) return;

        if (Warcraft.RollChance(SlowChance * 100f))
        {
            FrostSlowEffect.ApplyOrRefresh(@event.Attacker, @event.Userid, SlowDuration, SlowModifier);
        }
    }

    private sealed class FrostSlowEffect(CCSPlayerController attacker, CCSPlayerController victim, float duration, float slowModifier)
        : WarcraftEffect(victim, duration, onTickInterval: 0f)
    {
        private string _attackerName = attacker?.GetRealPlayerName() ?? string.Empty;
        private float _slowModifier = slowModifier;

        internal static void ApplyOrRefresh(CCSPlayerController attacker, CCSPlayerController victim, float duration, float slowModifier)
        {
            var effects = WarcraftPlugin.Instance?.EffectManager?.GetEffects();
            if (effects != null)
            {
                for (int i = 0; i < effects.Count; i++)
                {
                    if (effects[i] is FrostSlowEffect existing && existing.Owner?.Handle == victim?.Handle)
                    {
                        existing.Refresh(attacker, duration, slowModifier);
                        return;
                    }
                }
            }

            new FrostSlowEffect(attacker, victim, duration, slowModifier).Start();
        }

        private void Refresh(CCSPlayerController attacker, float duration, float slowModifier)
        {
            Duration = duration;
            RemainingDuration = duration;
            _slowModifier = Math.Min(_slowModifier, slowModifier);
            _attackerName = attacker?.GetRealPlayerName() ?? _attackerName;
            if (Owner.TryGetAlivePawn(out _))
            {
                SetVelocityMultiplier(Owner, _slowModifier, "frost");
                RefreshPlayerState(Owner);
            }
        }

        public override void OnStart()
        {
            if (!TryGetAliveOwnerPawn(out _)) return;
            SetVelocityMultiplier(Owner, _slowModifier, "frost");
            RefreshPlayerState(Owner);
            Owner.PrintToChat($" {ShopItem.Localizer["item.orb_of_frost.slowed", _attackerName]}");
        }

        public override void OnTick() { }

        public override void OnFinish()
        {
            if (Owner?.IsValid == true)
            {
                RemoveStateContributions(Owner, "frost");
                RefreshPlayerState(Owner);
            }
        }
    }
}
