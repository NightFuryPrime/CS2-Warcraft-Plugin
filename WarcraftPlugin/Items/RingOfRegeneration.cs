using CounterStrikeSharp.API.Core;
using System;
using System.Drawing;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Helpers;

namespace WarcraftPlugin.Items;

internal class RingOfRegeneration : ShopItem
{
    protected override string Name => "Ring of Regeneration";
    protected override FormattableString Description => $"Regen {RegenPerSecond} HP each sec.";
    internal override int Price { get; set; } = 3000;
    internal override Color Color { get; set; } = Color.FromArgb(255, 50, 205, 50); // LimeGreen for regeneration/healing

    [Configurable]
    internal int RegenPerSecond { get; set; } = 1;

    internal override void Apply(CCSPlayerController player)
    {
        new RingOfRegenerationEffect(player, RegenPerSecond).Start();
    }

    private class RingOfRegenerationEffect(CCSPlayerController owner, int regenPerSecond) : WarcraftEffect(owner, onTickInterval: 1f)
    {
        public override void OnStart() { }

        public override void OnTick()
        {
            if (regenPerSecond <= 0 || !TryGetAliveOwnerPawn(out var pawn)) return;
            if (pawn.Health < pawn.MaxHealth)
            {
                Owner.SetHp(Math.Min(pawn.Health + regenPerSecond, pawn.MaxHealth));
            }
        }

        public override void OnFinish() { }
    }
}
