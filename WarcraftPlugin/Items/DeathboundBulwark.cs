using CounterStrikeSharp.API.Core;
using System;
using System.Drawing;

namespace WarcraftPlugin.Items;

internal class DeathboundBulwark : ShopItem
{
    protected override string Name => "Deathbound Bulwark";
    protected override FormattableString Description => $"Reduce weapon damage taken by {(DamageReduction * 100):0.#}%";
    internal override int Price { get; set; } = 4000;
    internal override int DefensiveOrder => 60;
    internal override Color Color { get; set; } = Color.DarkSlateBlue;

    [Configurable]
    internal double DamageReduction { get; set; } = 0.25;

    internal override void Apply(CCSPlayerController player) { }

    internal override HookResult OnTakeDamagePre(in PreDamageContext context)
    {
        if (!context.IsWeaponHit || context.Info == null)
            return HookResult.Continue;

        var reduction = Math.Clamp(DamageReduction, 0.0, 0.9);
        if (reduction <= 0.0)
            return HookResult.Continue;

        context.Info.Damage = MathF.Max(0f, context.Info.Damage * (float)(1.0 - reduction));
        return HookResult.Continue;
    }
}
