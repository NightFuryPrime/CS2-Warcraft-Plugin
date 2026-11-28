using CounterStrikeSharp.API.Core;
using System;
using System.Drawing;
using WarcraftPlugin.Core;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Items;

internal class WeaponInsurance : ShopItem
{
    protected override string Name => "Weapon Insurance";
    protected override FormattableString Description => $"Restore your purchased weapons next round after death.";
    internal override int Price { get; set; } = 3500;
    internal override bool IsInstant => true;
    internal override Color Color { get; set; } = Color.Goldenrod;

    internal override bool CanPurchase(WarcraftPlayer wcPlayer, out string failureMessage)
    {
        if (WeaponInsuranceService.HasActiveOrPendingInsurance(wcPlayer?.Player))
        {
            failureMessage = Localizer != null ? Localizer["menu.shop.already_owned"] : "You already own this item.";
            return false;
        }

        failureMessage = null;
        return true;
    }

    internal override void Apply(CCSPlayerController player)
    {
        WeaponInsuranceService.GrantInsurance(player);
    }
}
