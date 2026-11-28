using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System.Linq;
using WarcraftPlugin.Core;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Menu.WarcraftMenu;

internal static class ShopMenu
{
    internal static void Show(WarcraftPlayer wcPlayer)
    {
        if (wcPlayer?.Player == null || !wcPlayer.Player.IsValid)
            return;

        var plugin = WarcraftPlugin.Instance;
        if (plugin == null)
            return;

        var builder = MenuBuilder.Create($"<font color='lightgrey' class='{FontSizes.FontSizeM}'>" + ShopItem.Localizer["menu.shop"] + "</font>", 4);

        builder.AddOptions(
            Shop.Items.Where(x => !x.IsDisabled).OrderBy(x => x.Price),
            item => $"<font color='{item.Color.ToHex()}' class='{FontSizes.FontSizeSm}'>{item.LocalizedName}</font><font class='{FontSizes.FontSizeSm}'> - </font><font color='lightgreen' class='{FontSizes.FontSizeSm}'>${item.Price}</font>",
            item => $"<font color='#D3D3D3' class='{FontSizes.FontSizeS}'>{item.LocalizedDescription}</font>",
            (player, option, itemPrototype) =>
            {
                if (player == null || !player.IsValid)
                    return;

                var currentWcPlayer = player.GetWarcraftPlayer();
                if (currentWcPlayer == null)
                {
                    player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                    player.PrintToChat($" {ChatColors.Red}Unable to access shop: player data not loaded.");
                    return;
                }

                var itemInstance = itemPrototype.Clone();

                if (!itemInstance.CanPurchase(currentWcPlayer, out var failureMessage))
                {
                    player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                    if (!string.IsNullOrWhiteSpace(failureMessage))
                    {
                        player.PrintToChat($" {ChatColors.Red}{failureMessage}");
                    }
                    return;
                }

                if (!itemInstance.IsInstant)
                {
                    var maxItems = WarcraftPlugin.Instance.Config.MaxInventoryItems;
                    if (maxItems < 1) maxItems = 1;
                    if (currentWcPlayer.Items.Count >= maxItems)
                    {
                        player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                        player.PrintToChat($" {ShopItem.Localizer["menu.shop.carry_limit", maxItems]}");
                        return;
                    }

                    if (currentWcPlayer.Items.Any(inv => inv.GetType() == itemInstance.GetType()))
                    {
                        player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                        player.PrintToChat($" {ShopItem.Localizer["menu.shop.already_owned"]}");
                        return;
                    }
                }

                var charged = false;
                try
                {
                    var moneyServices = player.InGameMoneyServices;
                    if (moneyServices == null || moneyServices.Account < itemInstance.Price)
                    {
                        player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                        player.PrintToChat($" {ShopItem.Localizer["menu.shop.not_enough_money"]}");
                        return;
                    }

                    moneyServices.Account -= itemInstance.Price;
                    charged = true;
                    Utilities.SetStateChanged(player,
                        "CCSPlayerController", "m_pInGameMoneyServices");
                }
                catch
                {
                    player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                    player.PrintToChat($" {ChatColors.Red}Unable to access shop funds right now.");
                    return;
                }

                var applied = false;
                try
                {
                    if (itemInstance.IsInstant)
                    {
                        itemInstance.Apply(player);
                        applied = true;
                    }
                    else if (currentWcPlayer.AddItem(itemInstance))
                    {
                        itemInstance.Apply(player);
                        applied = true;
                    }
                }
                catch
                {
                    currentWcPlayer.Items.Remove(itemInstance);
                    Refund(player, itemInstance.Price, charged);
                    player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                    player.PrintToChat($" {ChatColors.Red}Unable to apply item right now.");
                    return;
                }

                if (!applied)
                {
                    Refund(player, itemInstance.Price, charged);
                    player.PrintToChat($" {ShopItem.Localizer["menu.shop.already_owned"]}");
                    player.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                    return;
                }

                player.PlayLocalSound("sounds/buttons/button9.vsnd");
                player.PrintToChat($" {ShopItem.Localizer["menu.shop.bought", itemInstance.LocalizedName]}");
            });

        MenuManager.OpenMainMenu(wcPlayer.Player, builder.Build());
    }

    private static void Refund(CCSPlayerController player, int amount, bool charged)
    {
        if (!charged || amount <= 0 || player == null || !player.IsValid)
            return;

        try
        {
            var moneyServices = player.InGameMoneyServices;
            if (moneyServices == null)
                return;

            moneyServices.Account += amount;
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInGameMoneyServices");
        }
        catch
        {
            // ignore refund failures on invalid native state
        }
    }
}
