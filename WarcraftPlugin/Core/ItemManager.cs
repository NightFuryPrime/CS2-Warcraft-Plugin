using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Utils;
using System.Linq;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Core
{
    internal static class ItemManager
    {
        public static void ApplyItems(this WarcraftPlayer warcraftPlayer)
        {
            if (warcraftPlayer?.Items == null || warcraftPlayer.Player == null || !warcraftPlayer.Player.IsValid)
                return;

            var snapshot = warcraftPlayer.Items.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].Apply(warcraftPlayer.Player);
            }
        }

        public static HookResult OnPlayerTakeDamagePre(in PreDamageContext context)
        {
            var items = context.Victim?.GetWarcraftPlayer()?.Items;
            if (items == null || items.Count == 0)
                return HookResult.Continue;

            // Evaluate lower DefensiveOrder first (Evasion -> Damage Reduction) regardless of purchase order.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    bool isEvasionPass = item.DefensiveOrder < 50;
                    if ((pass == 0) != isEvasionPass)
                        continue;

                    var result = item.OnTakeDamagePre(in context);
                    if (result >= HookResult.Handled)
                        return result;
                }
            }

            return HookResult.Continue;
        }

        public static void OnPlayerHurtOther(EventPlayerHurtOther hurtOtherEvent)
        {
            if (Warcraft.SuppressesWeaponOnHitProcs)
                return;

            var attacker = hurtOtherEvent.Attacker;
            var victim = hurtOtherEvent.Userid;
            if (attacker == null || !attacker.IsValid || victim == null || !victim.IsValid)
                return;

            if (attacker.Handle == victim.Handle || victim.AllyOf(attacker))
                return;

            var items = attacker.GetWarcraftPlayer()?.Items;
            if (items == null || items.Count == 0)
                return;

            for (int i = 0; i < items.Count; i++)
            {
                if (i >= items.Count)
                    break;
                items[i]?.OnPlayerHurtOther(hurtOtherEvent);
            }
        }

        public static void OnPlayerHurt(EventPlayerHurt hurtEvent)
        {
            var victim = hurtEvent.Userid;
            var items = victim?.GetWarcraftPlayer()?.Items;
            if (items == null || items.Count == 0)
                return;

            for (int i = 0; i < items.Count; i++)
            {
                if (i >= items.Count)
                    break;
                items[i]?.OnPlayerHurt(hurtEvent);
            }
        }

        public static bool AddItem(this WarcraftPlayer warcraftPlayer, ShopItem item)
        {
            if (warcraftPlayer == null || item == null)
                return false;

            if (warcraftPlayer.Items.Any(inv => inv.GetType() == item.GetType()))
                return false;

            warcraftPlayer.Items.Add(item);
            return true;
        }

        public static void ClearItems(this WarcraftPlayer warcraftPlayer)
        {
            var items = warcraftPlayer?.Items;
            items?.Clear();
        }

        public static void PrintItemsOwned(this WarcraftPlayer warcraftPlayer)
        {
            var player = warcraftPlayer?.Player;
            if (player == null || !player.IsValid || player.IsBot)
                return;

            string itemsOwned = $" {ChatColors.Grey}None";
            if (warcraftPlayer.Items != null && warcraftPlayer.Items.Count > 0)
            {
                itemsOwned = string.Join(", ", warcraftPlayer.Items.Select(i =>
                    $"{ChatColors.Green}[{ChatColors.Gold}{i.LocalizedName}{ChatColors.Green}]"));
            }
            player.PrintToChat($" {WarcraftPlugin.Instance.Localizer["item.owned", itemsOwned]}");
        }
    }
}
