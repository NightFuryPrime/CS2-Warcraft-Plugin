using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Diagnostics;
using static CounterStrikeSharp.API.Core.Listeners;

namespace WarcraftPlugin.Core;

internal static class WarcraftInvisibilityManager
{
    private sealed class InvisibleState
    {
        public Color OriginalRender { get; init; }
        public Dictionary<string, float> Tokens { get; } = new(StringComparer.Ordinal);
    }

    private sealed class HiddenPlayerEntry
    {
        public CCSPlayerController Controller { get; set; }
        public IntPtr PawnHandle { get; set; }
        public int TeamNum { get; set; }
        public uint ControllerIndex { get; set; }
        public List<int> EntityIndices { get; } = new(12);
    }

    private static readonly Dictionary<IntPtr, InvisibleState> InvisiblePlayers = [];
    private static readonly List<HiddenPlayerEntry> InvisiblePlayerSnapshot = [];
    private static readonly Stack<HiddenPlayerEntry> EntryPool = new();
    private static bool _transmitRegistered;

    internal static int ActiveCount => InvisiblePlayers.Count;

    internal static void Add(CCSPlayerController player, string token, float percentInvisibility = 1f)
    {
        if (player == null || !player.IsValid || string.IsNullOrWhiteSpace(token))
            return;

        var pawn = player.PlayerPawn?.Value;
        if (pawn == null || !pawn.IsValid)
            return;

        if (!InvisiblePlayers.TryGetValue(player.Handle, out var state))
        {
            state = new InvisibleState { OriginalRender = pawn.Render };
            InvisiblePlayers[player.Handle] = state;
        }

        state.Tokens[token] = Math.Clamp(percentInvisibility, 0f, 1f);
        ApplyRender(pawn, state.OriginalRender, GetMaxInvisibility(state.Tokens));
        EnsureTransmitRegistered();
    }

    internal static void Remove(CCSPlayerController player, string token)
    {
        if (player == null || string.IsNullOrWhiteSpace(token))
            return;

        var handle = player.IsValid ? player.Handle : IntPtr.Zero;
        if (handle == IntPtr.Zero || !InvisiblePlayers.TryGetValue(handle, out var state))
            return;

        state.Tokens.Remove(token);
        if (state.Tokens.Count > 0)
        {
            if (player.TryGetAlivePawn(out var activePawn))
            {
                ApplyRender(activePawn, state.OriginalRender, GetMaxInvisibility(state.Tokens));
            }
            return;
        }

        InvisiblePlayers.Remove(handle);
        RestoreRender(player, state.OriginalRender);
        UnregisterTransmitIfUnused();
    }

    internal static bool IsInvisible(CCSPlayerController player)
    {
        return player != null && player.IsValid && InvisiblePlayers.ContainsKey(player.Handle);
    }

    internal static void Reset()
    {
        foreach (var player in PlayerCache.GetPlayers())
        {
            if (player == null || !player.IsValid || !InvisiblePlayers.TryGetValue(player.Handle, out var state))
                continue;

            RestoreRender(player, state.OriginalRender);
        }

        InvisiblePlayers.Clear();
        UnregisterTransmitIfUnused(force: true);
    }

    internal static void ResetPlayer(IntPtr playerHandle)
    {
        if (playerHandle == IntPtr.Zero)
            return;

        InvisiblePlayers.Remove(playerHandle);
        UnregisterTransmitIfUnused();
    }

    private static float GetMaxInvisibility(Dictionary<string, float> tokens)
    {
        var max = 0f;
        foreach (var value in tokens.Values)
        {
            if (value > max)
                max = value;
        }
        return max;
    }

    private static void ApplyRender(CCSPlayerPawn pawn, Color originalColor, float percentInvisibility)
    {
        if (pawn == null || !pawn.IsValid)
            return;

        var alpha = Math.Clamp(255 - (int)(255 * percentInvisibility), 0, 255);
        pawn.SetColor(Color.FromArgb(alpha, originalColor.R, originalColor.G, originalColor.B));
    }

    private static void RestoreRender(CCSPlayerController player, Color color)
    {
        if (player?.TryGetAlivePawn(out var pawn) != true)
            return;

        pawn.SetColor(color);
    }

    private static void EnsureTransmitRegistered()
    {
        if (_transmitRegistered || WarcraftPlugin.Instance == null)
            return;

        WarcraftPlugin.Instance.RegisterListener<CheckTransmit>(CheckTransmit);
        _transmitRegistered = true;
    }

    private static void UnregisterTransmitIfUnused(bool force = false)
    {
        if (!_transmitRegistered || WarcraftPlugin.Instance == null)
            return;

        if (!force && InvisiblePlayers.Count > 0)
            return;

        WarcraftPlugin.Instance.RemoveListener<CheckTransmit>(CheckTransmit);
        _transmitRegistered = false;
    }

    private static void CheckTransmit([CastFrom(typeof(nint))] CCheckTransmitInfoList infoList)
    {
        using var measurement = WarcraftPlugin.Instance?.PerformanceDiagnostics?.Measure(PerformanceMetric.InvisibilityTransmit) ?? default;
        if (InvisiblePlayers.Count == 0)
            return;

        BuildInvisiblePlayerSnapshot();
        if (InvisiblePlayerSnapshot.Count == 0)
            return;

        try
        {
            foreach (var (info, viewer) in infoList)
            {
                if (viewer == null || !viewer.IsValid || viewer.Team == CsTeam.Spectator)
                    continue;

                var viewerIndex = viewer.Index;
                var viewerPawn = viewer.PlayerPawn?.Value;
                var viewerTeamNum = viewerPawn?.IsValid == true ? viewerPawn.TeamNum : (int)viewer.Team;
                var observerTargetHandle = viewer.Pawn?.Value?.ObserverServices?.ObserverTarget.Value?.Handle ?? IntPtr.Zero;

                for (int i = 0; i < InvisiblePlayerSnapshot.Count; i++)
                {
                    var hidden = InvisiblePlayerSnapshot[i];
                    if (hidden.ControllerIndex == viewerIndex)
                        continue;

                    if (hidden.TeamNum == viewerTeamNum)
                        continue;

                    if (observerTargetHandle != IntPtr.Zero && hidden.PawnHandle == observerTargetHandle)
                        continue;

                    var indices = hidden.EntityIndices;
                    var transmitEntities = info.TransmitEntities;
                    for (int e = 0; e < indices.Count; e++)
                    {
                        transmitEntities.Remove(indices[e]);
                    }
                }
            }
        }
        finally
        {
            for (int i = 0; i < InvisiblePlayerSnapshot.Count; i++)
            {
                var entry = InvisiblePlayerSnapshot[i];
                entry.Controller = null;
                entry.EntityIndices.Clear();
                EntryPool.Push(entry);
            }
            InvisiblePlayerSnapshot.Clear();
        }
    }

    private static void BuildInvisiblePlayerSnapshot()
    {
        InvisiblePlayerSnapshot.Clear();
        foreach (var player in PlayerCache.GetPlayers())
        {
            if (player == null || !player.IsValid || !player.PawnIsAlive || !InvisiblePlayers.TryGetValue(player.Handle, out var state))
                continue;

            // Only strip networked entity transmit for fully invisible players (>= 99%); partial invisibility uses alpha fade only.
            if (GetMaxInvisibility(state.Tokens) < 0.99f)
                continue;

            var pawn = player.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid)
                continue;

            var entry = EntryPool.Count > 0 ? EntryPool.Pop() : new HiddenPlayerEntry();
            entry.Controller = player;
            entry.ControllerIndex = player.Index;
            entry.PawnHandle = player.Pawn?.Value?.Handle ?? pawn.Handle;
            entry.TeamNum = pawn.TeamNum;
            entry.EntityIndices.Clear();
            entry.EntityIndices.Add((int)pawn.Index);

            var weaponServices = pawn.WeaponServices;
            if (weaponServices != null)
            {
                var activeWeapon = weaponServices.ActiveWeapon?.Value;
                if (activeWeapon != null && activeWeapon.IsValid)
                    entry.EntityIndices.Add((int)activeWeapon.Index);

                if (weaponServices.MyWeapons != null)
                {
                    foreach (var weaponHandle in weaponServices.MyWeapons)
                    {
                        var weapon = weaponHandle?.Value;
                        if (weapon != null && weapon.IsValid &&
                            (activeWeapon == null || weapon.EntityHandle.Raw != activeWeapon.EntityHandle.Raw))
                        {
                            entry.EntityIndices.Add((int)weapon.Index);
                        }
                    }
                }
            }

            if (pawn.MyWearables != null)
            {
                foreach (var wearableHandle in pawn.MyWearables)
                {
                    var wearable = wearableHandle?.Value;
                    if (wearable != null && wearable.IsValid)
                        entry.EntityIndices.Add((int)wearable.Index);
                }
            }

            InvisiblePlayerSnapshot.Add(entry);
        }
    }
}
