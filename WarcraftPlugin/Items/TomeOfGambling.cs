using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Drawing;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Items;

internal class TomeOfGambling : ShopItem
{
    protected override string Name => "Tome of Gambling";
    protected override FormattableString Description => $"Chance to gain {MinXpGain}-{MaxXpGain} XP";
    internal override int Price { get; set; } = 8000;
    internal override bool IsInstant => true;
    internal override Color Color { get; set; } = Color.RosyBrown;

    [Configurable]
    internal int MinXpGain { get; set; } = 50;
    [Configurable]
    internal int MaxXpGain { get; set; } = 150;

    internal override bool CanPurchase(WarcraftPlayer wcPlayer, out string failureMessage)
    {
        if (wcPlayer == null || wcPlayer.IsMaxLevel || Math.Max(MinXpGain, MaxXpGain) <= 0)
        {
            failureMessage = "Already at maximum level.";
            return false;
        }

        failureMessage = null;
        return true;
    }

    internal override void Apply(CCSPlayerController player)
    {
        var min = Math.Max(0, Math.Min(MinXpGain, MaxXpGain));
        var max = Math.Max(min, Math.Max(MinXpGain, MaxXpGain));
        if (max <= 0)
            return;

        var upperExclusive = max == int.MaxValue ? int.MaxValue : max + 1;
        var xpGain = min == upperExclusive ? min : RandomProvider.Next(min, upperExclusive);
        WarcraftPlugin.Instance.XpSystem.AddXp(player, xpGain);
        player.PrintToChat($" {ChatColors.Gold}+{xpGain} XP{ChatColors.Default}");
    }
}
