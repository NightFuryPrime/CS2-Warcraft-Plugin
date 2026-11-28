using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using WarcraftPlugin.Items;
using WarcraftPlugin.Helpers;

namespace WarcraftPlugin.Core
{
    internal static class WeaponInsuranceService
    {
        private sealed class InsuranceState
        {
            internal bool TokenActive;
            internal bool PendingRespawn;
            internal readonly List<string> Weapons = [];
            internal readonly List<string> LastAliveLoadout = [];
        }

        private static readonly Dictionary<ulong, InsuranceState> States = [];

        private static ulong GetKey(CCSPlayerController player)
        {
            if (player == null || !player.IsValid)
                return 0;

            return player.SteamID != 0
                ? player.SteamID
                : (ulong)player.Handle.ToInt64();
        }

        private static InsuranceState GetOrCreateState(CCSPlayerController player)
        {
            var key = GetKey(player);
            if (key == 0)
                return null;

            if (!States.TryGetValue(key, out var state))
            {
                state = new InsuranceState();
                States[key] = state;
            }

            return state;
        }

        internal static bool HasActiveOrPendingInsurance(CCSPlayerController player)
        {
            var key = GetKey(player);
            return key != 0 && States.TryGetValue(key, out var state) && (state.TokenActive || state.PendingRespawn);
        }

        internal static void RecordEquippedWeapons(CCSPlayerController player)
        {
            var key = GetKey(player);
            if (key == 0 || !States.TryGetValue(key, out var state) || !state.TokenActive || !player.IsAlive())
                return;

            var snapshot = CaptureLoadout(player);
            if (snapshot.Count > 0)
            {
                state.LastAliveLoadout.Clear();
                state.LastAliveLoadout.AddRange(snapshot);
            }
        }

        internal static void GrantInsurance(CCSPlayerController player)
        {
            if (player == null || !player.IsValid)
                return;

            var state = GetOrCreateState(player);
            if (state == null)
                return;

            state.TokenActive = true;
            state.PendingRespawn = false;
            state.Weapons.Clear();
            state.LastAliveLoadout.Clear();
            RecordEquippedWeapons(player);

            player.PrintToChat($" {ShopItem.Localizer["item.weapon_insurance.granted"]}");
        }

        private static List<string> CaptureLoadout(CCSPlayerController player)
        {
            var snapshot = new List<string>();
            if (!player.TryGetPawn(out var pawn))
                return snapshot;

            var weaponServices = pawn.WeaponServices;
            if (weaponServices?.MyWeapons == null)
                return snapshot;

            foreach (var weaponHandle in weaponServices.MyWeapons)
            {
                var weapon = weaponHandle?.Value;
                if (weapon == null || !weapon.IsValid) continue;

                var ccsWeapon = weapon.As<CCSWeaponBase>();
                var vdataName = ccsWeapon?.VData?.Name;
                var name = !string.IsNullOrWhiteSpace(vdataName) ? vdataName : weapon.DesignerName;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var normalized = WeaponTypes.NormalizeName(name);
                if (WeaponTypes.IsKnife(normalized) ||
                    normalized.Equals("c4", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Equals("taser", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Equals("healthshot", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!name.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase))
                {
                    name = $"weapon_{normalized}";
                }

                if (snapshot.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))
                    continue;

                snapshot.Add(name);
            }

            return snapshot;
        }

        internal static void HandlePlayerDeath(CCSPlayerController player)
        {
            if (player == null || !player.IsValid)
                return;

            var key = GetKey(player);
            if (key == 0 || !States.TryGetValue(key, out var state) || !state.TokenActive)
                return;

            var snapshot = CaptureLoadout(player);
            if (snapshot.Count == 0 && state.LastAliveLoadout.Count > 0)
            {
                snapshot.AddRange(state.LastAliveLoadout);
            }

            state.LastAliveLoadout.Clear();

            if (snapshot.Count == 0)
            {
                state.TokenActive = false;
                return;
            }

            state.Weapons.Clear();
            state.Weapons.AddRange(snapshot);
            state.TokenActive = false;
            state.PendingRespawn = true;
        }

        internal static void HandlePlayerSpawn(CCSPlayerController player)
        {
            if (player == null || !player.IsValid || !player.IsAlive() ||
                player.Team is not (CounterStrikeSharp.API.Modules.Utils.CsTeam.Terrorist or CounterStrikeSharp.API.Modules.Utils.CsTeam.CounterTerrorist))
                return;

            var key = GetKey(player);
            if (key == 0 || !States.TryGetValue(key, out var state) || !state.PendingRespawn || state.Weapons.Count == 0)
                return;

            state.PendingRespawn = false;
            var loadout = state.Weapons.ToList();
            state.Weapons.Clear();

            Server.NextFrame(() =>
            {
                if (player == null || !player.IsValid || !player.IsAlive())
                    return;

                if (loadout.Any(IsPrimaryWeapon))
                {
                    player.RemoveWeaponBySlot(gear_slot_t.GEAR_SLOT_RIFLE);
                }

                if (loadout.Any(IsPistolWeapon))
                {
                    player.RemoveWeaponBySlot(gear_slot_t.GEAR_SLOT_PISTOL);
                }

                foreach (var weaponName in loadout)
                {
                    try
                    {
                        player.GiveWeapon(weaponName);
                    }
                    catch
                    {
                        // ignore failures for weapons that can no longer be given
                    }
                }

                player.PrintToChat($" {ShopItem.Localizer["item.weapon_insurance.applied"]}");
            });
        }

        internal static bool IsPistolWeapon(string weaponName)
        {
            return WeaponTypes.Pistols.Contains(WeaponTypes.NormalizeName(weaponName));
        }

        internal static bool IsPrimaryWeapon(string weaponName)
        {
            var normalized = WeaponTypes.NormalizeName(weaponName);
            return WeaponTypes.Rifles.Contains(normalized) ||
                   WeaponTypes.Snipers.Contains(normalized) ||
                   WeaponTypes.SMGs.Contains(normalized) ||
                   WeaponTypes.Shotguns.Contains(normalized) ||
                   WeaponTypes.Heavy.Contains(normalized);
        }

        internal static void Clear(CCSPlayerController player)
        {
            var key = GetKey(player);
            States.Remove(key);
        }

        internal static void Clear(ulong steamId, IntPtr handle)
        {
            if (steamId != 0)
                States.Remove(steamId);

            if (handle != IntPtr.Zero)
                States.Remove((ulong)handle.ToInt64());
        }

        internal static void Reset()
        {
            States.Clear();
        }
    }
}
