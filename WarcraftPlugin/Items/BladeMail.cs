using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Drawing;
using WarcraftPlugin.Events;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Items;

internal class BladeMail : ShopItem
{
    protected override string Name => "Blademail";
    protected override FormattableString Description => $"{ReflectChance * 100:0.#}% chance to reflect {ReflectPercent * 100:0.#}% of incoming weapon damage";
    internal override int Price { get; set; } = 10000;
    internal override int DefensiveOrder => 100;
    internal override Color Color { get; set; } = Color.Crimson;

    [Configurable] internal double ReflectChance { get; set; } = 0.5;
    [Configurable] internal double ReflectPercent { get; set; } = 0.33;

    internal override void Apply(CCSPlayerController player) { }

    internal override void OnPlayerHurt(EventPlayerHurt @event)
    {
        if (Warcraft.SuppressesWeaponOnHitProcs)
            return;

        var victim = @event.Userid;
        var attacker = @event.Attacker;

        if (victim == null || !victim.IsValid || attacker == null || !attacker.IsAlive())
            return;

        if (attacker.Handle == victim.Handle || attacker.AllyOf(victim))
            return;

        if (@event.DmgHealth <= 0 || string.IsNullOrWhiteSpace(@event.Weapon) ||
            @event.Weapon is "planted_c4" or "world" or "inferno" or "hegrenade" or "molotov" or "incgrenade" or "flashbang" or "smokegrenade" or "decoy")
            return;

        if (!Warcraft.RollChance((float)(Math.Clamp(ReflectChance, 0.0, 1.0) * 100)))
            return;

        var preHitHealth = EventSystem.LastVictimHealthBeforeDamage;
        var effectiveDamage = preHitHealth > 0 ? Math.Min(@event.DmgHealth, preHitHealth) : Math.Min(@event.DmgHealth, 150);
        var reflect = (int)Math.Round(effectiveDamage * Math.Clamp(ReflectPercent, 0.0, 2.0));
        if (reflect <= 0)
            return;

        attacker.TakeDamage(reflect, victim, KillFeedIcon.knife, abilityName: null, damageKind: DamageKind.Reflected);
        if (victim.IsValid)
        {
            victim.PrintToChat($" {ChatColors.Green}{LocalizedName}{ChatColors.Default}: {ChatColors.Gold}{reflect}{ChatColors.Default} damage returned to {attacker.GetRealPlayerName()}");
        }
    }
}
