using System;
using System.Linq;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Helpers;

namespace WarcraftPlugin.Core.Effects.Shared
{
    internal sealed class GrenadeSupplyEffect(
        CCSPlayerController owner,
        string grenadeName,
        float grenadeInterval,
        string displayName)
        : WarcraftEffect(owner, onTickInterval: Math.Max(1f, grenadeInterval))
    {
        public override void OnStart() { }

        public override void OnTick()
        {
            if (string.IsNullOrWhiteSpace(grenadeName) || !Owner.TryGetAlivePawn(out var pawn))
                return;

            var services = pawn.WeaponServices;
            if (services?.MyWeapons == null)
                return;

            bool hasGrenade = false;
            foreach (var weaponHandle in services.MyWeapons)
            {
                if (weaponHandle != null && weaponHandle.IsValid && weaponHandle.Value is { IsValid: true } weapon &&
                    string.Equals(weapon.DesignerName, grenadeName, StringComparison.Ordinal))
                {
                    hasGrenade = true;
                    break;
                }
            }
            if (hasGrenade)
                return;

            var given = Owner.GiveWeapon<CBasePlayerWeapon>(grenadeName);
            if (given != null && given.IsValid)
            {
                Owner.PrintToChat($" {ChatColors.Green}+{displayName}{ChatColors.Default}");
            }
        }

        public override void OnFinish() { }
    }
}
