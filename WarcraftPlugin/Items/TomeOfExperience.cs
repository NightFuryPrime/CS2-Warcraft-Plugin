using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Drawing;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Items;

internal class TomeOfExperience : ShopItem
{
    protected override string Name => "Tome of Experience";
    protected override FormattableString Description => $"Gain {XpGain}XP";
    internal override int Price { get; set; } = 4000;
    internal override bool IsInstant => true;
    internal override Color Color { get; set; } = Color.Brown;

    [Configurable]
    internal int XpGain { get; set; } = 50;

    internal override bool CanPurchase(WarcraftPlayer wcPlayer, out string failureMessage)
    {
        if (wcPlayer == null || wcPlayer.IsMaxLevel || XpGain <= 0)
        {
            failureMessage = "Already at maximum level.";
            return false;
        }

        failureMessage = null;
        return true;
    }

    internal override void Apply(CCSPlayerController player)
    {
        var xpGain = Math.Max(0, XpGain);
        if (xpGain <= 0)
            return;

        WarcraftPlugin.Instance.XpSystem.AddXp(player, xpGain);
        player.PrintToChat($" {ChatColors.Gold}+{xpGain} XP{ChatColors.Default}");
    }
}
