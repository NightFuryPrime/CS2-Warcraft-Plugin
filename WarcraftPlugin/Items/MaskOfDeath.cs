using CounterStrikeSharp.API.Core;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using System;
using System.Drawing;

namespace WarcraftPlugin.Items;

internal class MaskOfDeath : ShopItem
{
    protected override string Name => "Mask of Death";
    protected override FormattableString Description => $"{LifeStealChance * 100}% Chance to Heal {LifeStealPercent * 100}% of Weapon Damage dealt";
    internal override int Price { get; set; } = 4000;
    internal override Color Color { get; set; } = Color.FromArgb(255, 220, 20, 60); // Crimson for lifesteal/offensive

    [Configurable]
    internal double LifeStealChance { get; set; } = 0.5;
    [Configurable]
    internal double LifeStealPercent { get; set; } = 0.15;

    internal override void Apply(CCSPlayerController player) { }

    internal override void OnPlayerHurtOther(EventPlayerHurtOther @event)
    {
        if (@event.DmgHealth <= 0 || @event.Attacker == null || !@event.Attacker.IsAlive()) return;
        if (!@event.Attacker.TryGetAlivePawn(out var pawn) || pawn.Health >= pawn.MaxHealth) return;

        if (Warcraft.RollChance((float)(LifeStealChance * 100)))
        {
            var effectiveDamage = Math.Min(@event.DmgHealth, 150);
            var heal = (int)Math.Ceiling(effectiveDamage * LifeStealPercent);
            if (heal <= 0) return;

            var newHp = Math.Min(pawn.Health + heal, pawn.MaxHealth);
            @event.Attacker.SetHp(newHp);
        }
    }
}
