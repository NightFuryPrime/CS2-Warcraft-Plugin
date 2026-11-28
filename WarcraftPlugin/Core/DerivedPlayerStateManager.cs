using System;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using WarcraftPlugin.Helpers;

namespace WarcraftPlugin.Core;

internal sealed class DerivedPlayerStateModel
{
    public bool VelocityModified { get; private set; }
    public bool GravityModified { get; private set; }
    public bool MaxSpeedModified { get; private set; }
    public bool MaxHealthModified { get; private set; }

    public float BaseVelocityModifier { get; private set; } = 1f;
    public float BaseGravityScale { get; private set; } = 1f;
    public float BaseMaxSpeed { get; private set; } = 250f;
    public int BaseMaxHealth { get; private set; } = 100;

    public Dictionary<string, float> VelocityMultipliers { get; } = [];
    public Dictionary<string, float> VelocityAdditives { get; } = [];
    public Dictionary<string, float> GravityMultipliers { get; } = [];
    public Dictionary<string, float> GravityAdditives { get; } = [];
    public Dictionary<string, float> MaxSpeedMultipliers { get; } = [];
    public Dictionary<string, int> MaxHealthBonuses { get; } = [];

    public bool HasVelocityContribution => VelocityMultipliers.Count > 0 || VelocityAdditives.Count > 0;
    public bool HasGravityContribution => GravityMultipliers.Count > 0 || GravityAdditives.Count > 0;
    public bool HasMaxSpeedContribution => MaxSpeedMultipliers.Count > 0;
    public bool HasMaxHealthContribution => MaxHealthBonuses.Count > 0;

    public bool HasAnyContribution =>
        HasVelocityContribution ||
        HasGravityContribution ||
        HasMaxSpeedContribution ||
        HasMaxHealthContribution;

    public void CaptureUnmodifiedBaselines(float pawnVelocity, float pawnGravity, float? pawnMaxSpeed, int pawnMaxHealth, bool force = false)
    {
        if (force || (!VelocityModified && !HasVelocityContribution))
        {
            BaseVelocityModifier = pawnVelocity > 0f ? pawnVelocity : 1f;
        }

        if (force || (!GravityModified && !HasGravityContribution))
        {
            BaseGravityScale = pawnGravity > 0f ? pawnGravity : 1f;
        }

        if ((force || (!MaxSpeedModified && !HasMaxSpeedContribution)) && pawnMaxSpeed is > 0f)
        {
            BaseMaxSpeed = pawnMaxSpeed.Value;
        }

        if (force || (!MaxHealthModified && !HasMaxHealthContribution))
        {
            BaseMaxHealth = pawnMaxHealth > 0 ? pawnMaxHealth : 100;
        }
    }

    public void CaptureVelocityBaselineIfUnmodified(float pawnVelocity)
    {
        if (!VelocityModified && !HasVelocityContribution)
            BaseVelocityModifier = pawnVelocity > 0f ? pawnVelocity : 1f;
    }

    public void CaptureGravityBaselineIfUnmodified(float pawnGravity)
    {
        if (!GravityModified && !HasGravityContribution)
            BaseGravityScale = pawnGravity > 0f ? pawnGravity : 1f;
    }

    public void CaptureMaxSpeedBaselineIfUnmodified(float pawnMaxSpeed)
    {
        if (!MaxSpeedModified && !HasMaxSpeedContribution && pawnMaxSpeed > 0f)
            BaseMaxSpeed = pawnMaxSpeed;
    }

    public void CaptureMaxHealthBaselineIfUnmodified(int pawnMaxHealth)
    {
        if (!MaxHealthModified && !HasMaxHealthContribution && pawnMaxHealth > 0)
            BaseMaxHealth = pawnMaxHealth;
    }

    public void RemoveKey(string key)
    {
        VelocityMultipliers.Remove(key);
        VelocityAdditives.Remove(key);
        GravityMultipliers.Remove(key);
        GravityAdditives.Remove(key);
        MaxSpeedMultipliers.Remove(key);
        MaxHealthBonuses.Remove(key);
    }

    public (bool HasContribution, float Velocity) PeekVelocity()
    {
        if (!HasVelocityContribution)
            return (false, BaseVelocityModifier);

        return (true, Math.Max(0f, (BaseVelocityModifier + Sum(VelocityAdditives)) * Product(VelocityMultipliers)));
    }

    public (bool ApplyVelocity, float Velocity, bool ApplyGravity, float Gravity, bool ApplyMaxSpeed, float MaxSpeed, bool ApplyMaxHealth, int MaxHealth) Evaluate()
    {
        bool applyVelocity = false;
        float velocity = BaseVelocityModifier;
        if (HasVelocityContribution)
        {
            velocity = Math.Max(0f, (BaseVelocityModifier + Sum(VelocityAdditives)) * Product(VelocityMultipliers));
            VelocityModified = true;
            applyVelocity = true;
        }
        else if (VelocityModified)
        {
            velocity = BaseVelocityModifier;
            VelocityModified = false;
            applyVelocity = true;
        }

        bool applyGravity = false;
        float gravity = BaseGravityScale;
        if (HasGravityContribution)
        {
            gravity = Math.Max(0.05f, (BaseGravityScale + Sum(GravityAdditives)) * Product(GravityMultipliers));
            GravityModified = true;
            applyGravity = true;
        }
        else if (GravityModified)
        {
            gravity = BaseGravityScale;
            GravityModified = false;
            applyGravity = true;
        }

        bool applyMaxSpeed = false;
        float maxSpeed = BaseMaxSpeed;
        if (HasMaxSpeedContribution)
        {
            maxSpeed = Math.Max(0f, BaseMaxSpeed * Product(MaxSpeedMultipliers));
            MaxSpeedModified = true;
            applyMaxSpeed = true;
        }
        else if (MaxSpeedModified)
        {
            maxSpeed = BaseMaxSpeed;
            MaxSpeedModified = false;
            applyMaxSpeed = true;
        }

        bool applyMaxHealth = false;
        int maxHealth = BaseMaxHealth;
        if (HasMaxHealthContribution)
        {
            maxHealth = Math.Max(1, BaseMaxHealth + Sum(MaxHealthBonuses));
            MaxHealthModified = true;
            applyMaxHealth = true;
        }
        else if (MaxHealthModified)
        {
            maxHealth = BaseMaxHealth;
            MaxHealthModified = false;
            applyMaxHealth = true;
        }

        return (applyVelocity, velocity, applyGravity, gravity, applyMaxSpeed, maxSpeed, applyMaxHealth, maxHealth);
    }

    private static float Sum(Dictionary<string, float> values)
    {
        var sum = 0f;
        foreach (var value in values.Values)
            sum += value;
        return sum;
    }

    private static int Sum(Dictionary<string, int> values)
    {
        var sum = 0;
        foreach (var value in values.Values)
            sum += value;
        return sum;
    }

    private static float Product(Dictionary<string, float> values)
    {
        var product = 1f;
        foreach (var value in values.Values)
            product *= value;
        return product;
    }
}

internal static class DerivedPlayerStateManager
{
    private sealed class PlayerStateEntry(CCSPlayerController controller, DerivedPlayerStateModel model)
    {
        public CCSPlayerController Controller { get; set; } = controller;
        public DerivedPlayerStateModel Model { get; } = model;
        public int SyncTickCounter { get; set; }
    }

    private static readonly Dictionary<IntPtr, PlayerStateEntry> States = [];

    internal static void ResetPlayer(CCSPlayerController player)
    {
        if (player == null)
            return;

        States.Remove(player.Handle);
    }

    internal static void ResetPlayer(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
            return;

        States.Remove(handle);
    }

    internal static void ClearAll() => States.Clear();

    internal static void MaintainActiveStates()
    {
        if (States.Count == 0)
            return;

        foreach (var kvp in States)
        {
            var entry = kvp.Value;
            var state = entry.Model;
            if (!state.HasVelocityContribution)
                continue;

            var player = entry.Controller;
            if (player == null || !player.IsValid || player.Handle != kvp.Key || !player.TryGetAlivePawn(out var pawn))
                continue;

            if (CS2MenuManager.API.Class.MenuManager.GetActiveMenu(player) is CS2MenuManager.API.Menu.WasdMenuInstance wasdInstance &&
                wasdInstance.Menu is CS2MenuManager.API.Menu.WasdMenu wasdMenu &&
                wasdMenu.WasdMenu_FreezePlayer)
            {
                continue;
            }

            var (hasContribution, targetVelocity) = state.PeekVelocity();
            if (!hasContribution)
                continue;

            if (targetVelocity < 1.0f)
            {
                // CS2's movement engine automatically recovers m_flVelocityModifier toward 1.0 every tick (+0.4/s).
                // Re-apply active sub-1.0 modifiers (stuns, slows, freezes, overlapping buffs+slows) so they do not decay early.
                if (Math.Abs(pawn.VelocityModifier - targetVelocity) > 0.0005f)
                {
                    pawn.VelocityModifier = targetVelocity;
                    entry.SyncTickCounter++;
                    if (entry.SyncTickCounter >= 8)
                    {
                        entry.SyncTickCounter = 0;
                        Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
                    }
                }
            }
            else if (targetVelocity > 1.0f && Math.Abs(pawn.VelocityModifier - 1.0f) < 0.01f)
            {
                // Restore speed buffs if weapon equip/switch reset m_flVelocityModifier to 1.0 without overriding bullet tagging.
                pawn.VelocityModifier = targetVelocity;
                Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
            }
        }
    }

    internal static void RestoreAfterExternalFreeze(CCSPlayerController player, CCSPlayerPawn pawn, float fallbackModifier)
    {
        var safeFallback = fallbackModifier > 0f ? fallbackModifier : 1.0f;
        pawn.VelocityModifier = safeFallback;
        Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");

        if (player != null && player.IsValid && States.TryGetValue(player.Handle, out var entry) && (entry.Model.HasVelocityContribution || entry.Model.VelocityModified))
        {
            ApplyState(player, pawn, entry.Model);
        }
    }

    internal static void SetVelocityMultiplier(CCSPlayerController player, string key, float multiplier)
    {
        SetContribution(
            player,
            key,
            multiplier,
            static state => state.VelocityMultipliers,
            static (state, pawn) => state.CaptureVelocityBaselineIfUnmodified(pawn.VelocityModifier));
    }

    internal static void SetVelocityAdditive(CCSPlayerController player, string key, float additive)
    {
        SetContribution(
            player,
            key,
            additive,
            static state => state.VelocityAdditives,
            static (state, pawn) => state.CaptureVelocityBaselineIfUnmodified(pawn.VelocityModifier));
    }

    internal static void SetGravityMultiplier(CCSPlayerController player, string key, float multiplier)
    {
        SetContribution(
            player,
            key,
            multiplier,
            static state => state.GravityMultipliers,
            static (state, pawn) => state.CaptureGravityBaselineIfUnmodified(pawn.GravityScale));
    }

    internal static void SetGravityAdditive(CCSPlayerController player, string key, float additive)
    {
        SetContribution(
            player,
            key,
            additive,
            static state => state.GravityAdditives,
            static (state, pawn) => state.CaptureGravityBaselineIfUnmodified(pawn.GravityScale));
    }

    internal static void SetMaxSpeedMultiplier(CCSPlayerController player, string key, float multiplier)
    {
        SetContribution(
            player,
            key,
            multiplier,
            static state => state.MaxSpeedMultipliers,
            static (state, pawn) =>
            {
                if (pawn.MovementServices != null)
                    state.CaptureMaxSpeedBaselineIfUnmodified(pawn.MovementServices.Maxspeed);
            });
    }

    internal static void SetMaxHealthBonus(CCSPlayerController player, string key, int bonus)
    {
        SetContribution(
            player,
            key,
            bonus,
            static state => state.MaxHealthBonuses,
            static (state, pawn) => state.CaptureMaxHealthBaselineIfUnmodified(pawn.MaxHealth));
    }

    internal static void RemoveContribution(CCSPlayerController player, string key)
    {
        if (player == null || string.IsNullOrWhiteSpace(key) || !States.TryGetValue(player.Handle, out var entry))
            return;

        entry.Model.RemoveKey(key);
    }

    internal static void RefreshDerivedPlayerState(CCSPlayerController player, bool resetBaseline = false)
    {
        if (!player.TryGetAlivePawn(out var pawn))
            return;

        var state = GetOrCreateState(player);
        state.CaptureUnmodifiedBaselines(
            pawn.VelocityModifier,
            pawn.GravityScale,
            pawn.MovementServices?.Maxspeed,
            pawn.MaxHealth,
            resetBaseline);
        ApplyState(player, pawn, state);
    }

    private static void SetContribution<TValue>(
        CCSPlayerController player,
        string key,
        TValue value,
        Func<DerivedPlayerStateModel, Dictionary<string, TValue>> selector,
        Action<DerivedPlayerStateModel, CCSPlayerPawn> captureBaseline)
    {
        if (player == null || !player.IsValid || string.IsNullOrWhiteSpace(key))
            return;

        var state = GetOrCreateState(player);
        if (player.TryGetAlivePawn(out var pawn))
        {
            captureBaseline?.Invoke(state, pawn);
        }

        selector(state)[key] = value;
    }

    private static DerivedPlayerStateModel GetOrCreateState(CCSPlayerController player)
    {
        if (!States.TryGetValue(player.Handle, out var entry))
        {
            entry = new PlayerStateEntry(player, new DerivedPlayerStateModel());
            States[player.Handle] = entry;
        }
        else
        {
            entry.Controller = player;
        }

        return entry.Model;
    }

    private static void ApplyState(CCSPlayerController player, CCSPlayerPawn pawn, DerivedPlayerStateModel state)
    {
        var evaluated = state.Evaluate();

        if (evaluated.ApplyVelocity && Math.Abs(pawn.VelocityModifier - evaluated.Velocity) > 0.0001f)
        {
            pawn.VelocityModifier = evaluated.Velocity;
            Warcraft.SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
        }
        else if (evaluated.ApplyVelocity)
        {
            pawn.VelocityModifier = evaluated.Velocity;
        }

        if (evaluated.ApplyGravity && Math.Abs(pawn.GravityScale - evaluated.Gravity) > 0.0001f)
        {
            pawn.GravityScale = evaluated.Gravity;
            Warcraft.SafeSetStateChanged(pawn, "CBaseEntity", "m_flGravityScale");
        }
        else if (evaluated.ApplyGravity)
        {
            pawn.GravityScale = evaluated.Gravity;
        }

        if (evaluated.ApplyMaxSpeed && pawn.MovementServices != null)
        {
            pawn.MovementServices.Maxspeed = evaluated.MaxSpeed;
            Warcraft.SafeSetStateChanged(pawn, "CBasePlayerPawn", "m_pMovementServices");
        }

        if (evaluated.ApplyMaxHealth && pawn.MaxHealth != evaluated.MaxHealth)
        {
            pawn.MaxHealth = evaluated.MaxHealth;
            Warcraft.SafeSetStateChanged(pawn, "CBaseEntity", "m_iMaxHealth");

            if (pawn.Health > evaluated.MaxHealth)
            {
                player.SetHp(evaluated.MaxHealth);
            }
        }
    }
}
