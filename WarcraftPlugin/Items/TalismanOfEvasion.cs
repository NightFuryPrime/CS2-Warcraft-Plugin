using CounterStrikeSharp.API.Core;
using System;
using System.Drawing;
using WarcraftPlugin.Helpers;

namespace WarcraftPlugin.Items;

internal class TalismanOfEvasion : ShopItem
{
    protected override string Name => "Talisman of Evasion";
    protected override FormattableString Description => $"{EvasionChance * 100}% chance to evade";
    internal override int Price { get; set; } = 4000;
    internal override int DefensiveOrder => 10;
    internal override Color Color { get; set; } = Color.FromArgb(255, 138, 43, 226); // BlueViolet for evasion/rare  

    [Configurable]
    internal double EvasionChance { get; set; } = 0.2; // 20% chance to evade  

    internal override void Apply(CCSPlayerController player) { }

    internal override HookResult OnTakeDamagePre(in PreDamageContext context)
    {
        if (!context.IsEnemyAttacker || context.IsWorldOrBomb)
            return HookResult.Continue;

        if (Warcraft.RollChance((float)(Math.Clamp(EvasionChance, 0.0, 0.9) * 100)))
        {
            context.VictimPawn?.EmitSound("BulletBy.Subsonic", volume: 0.2f);
            return HookResult.Handled;
        }

        return HookResult.Continue;
    }
}
