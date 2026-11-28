using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using WarcraftPlugin.Events.ExtendedEvents;
using System;
using WarcraftPlugin.Helpers;
using CounterStrikeSharp.API;
using System.Drawing;

namespace WarcraftPlugin.Items;

internal class MoneySiphonScepter : ShopItem
{
#pragma warning disable CS0618 // CounterStrikeSharp 1.0.381 only exposes C++ engine ConVar lookup via ConVar.Find.
    private static ConVar? _maxMoneyConVar;
    private static bool _maxMoneyLookupAttempted;
#pragma warning restore CS0618

    protected override string Name => "Money Siphon Scepter";
    protected override FormattableString Description => $"Steal {MoneyStealPercent * 100}% of enemy money on hit";
    internal override int Price { get; set; } = 3000;
    internal override Color Color { get; set; } = Color.FromArgb(255, 255, 215, 0); // Gold for money/unique

    [Configurable]
    internal float MoneyStealPercent { get; set; } = 0.02f;

    internal override void Apply(CCSPlayerController player) { }

    private static int GetMaxMoney()
    {
        if (!_maxMoneyLookupAttempted)
        {
            _maxMoneyLookupAttempted = true;
#pragma warning disable CS0618
            _maxMoneyConVar = ConVar.Find("mp_maxmoney");
#pragma warning restore CS0618
        }

        return _maxMoneyConVar?.GetPrimitiveValue<int>() ?? 16000;
    }

    internal override void OnPlayerHurtOther(EventPlayerHurtOther @event)
    {
        if (@event.DmgHealth <= 0) return;
        if (@event.Attacker == null || !@event.Attacker.IsAlive()) return;
        if (@event.Userid == null || !@event.Userid.IsAlive()) return;

        try
        {
            var victimServices = @event.Userid.InGameMoneyServices;
            var attackerServices = @event.Attacker.InGameMoneyServices;
            if (victimServices == null || attackerServices == null) return;

            int victimMoney = victimServices.Account;
            int stealAmount = (int)Math.Floor(victimMoney * MoneyStealPercent);
            if (stealAmount <= 0) return;

            var maxMoney = GetMaxMoney();
            victimServices.Account = Math.Max(0, victimMoney - stealAmount);
            attackerServices.Account = Math.Min(maxMoney, attackerServices.Account + stealAmount);

            Utilities.SetStateChanged(@event.Userid, "CCSPlayerController", "m_pInGameMoneyServices");
            Utilities.SetStateChanged(@event.Attacker, "CCSPlayerController", "m_pInGameMoneyServices");

            @event.Attacker.PrintToChat($" {Localizer["item.money_siphon_scepter.steal", stealAmount, @event.Userid.GetRealPlayerName()]}");
            @event.Userid.PrintToChat($" {Localizer["item.money_siphon_scepter.stolen", stealAmount, @event.Attacker.GetRealPlayerName()]}");
        }
        catch
        {
            // ignore if money services not available
        }
    }
}
