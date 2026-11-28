using CounterStrikeSharp.API.Core;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using WarcraftPlugin.Core;
using System.Drawing;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Effects.Shared;
using System.Collections.Generic;
using WarcraftPlugin.Events.ExtendedEvents;
using System;

namespace WarcraftPlugin.Classes
{
    internal partial class Shadowblade : WarcraftClass
    {
        private const string CloakSpeedKey = "shadowblade-cloak";
        internal const string VenomSourceKey = "shadowblade";
        public override string DisplayName => "Shadowblade";
        public override bool AppliesDefaultModel => true;
        public override DefaultClassModel DefaultModel => new()
        {
            TModel = "characters/models/ctm_st6/ctm_st6_variantn.vmdl",
            CTModel = "characters/models/ctm_st6/ctm_st6_variantn.vmdl"
        };

        public override List<string> PreloadResources =>
        [
            "characters/models/ctm_st6/ctm_st6_variantn.vmdl"
        ];

        public override Color DefaultColor => Color.Violet;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Shadowstep", "4/8/12/16/20% chance to teleport behind the attacker when taking damage."),
            new WarcraftAbility("Evasion", "6/12/18/24/30% chance to completely dodge incoming damage."),
            new WarcraftAbility("Venom Strike", "Your attacks poison enemies, dealing 1/2/3/4/5 damage per second for 4s."),
            new WarcraftCooldownAbility("Cloak of Shadows", "Turn invisible and move faster for 6s", 40f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        private const float _venomDuration = 4f;
        private readonly float _cloakDuration = 6f;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerHurt>(PlayerHurt, HookMode.Pre)
                .Hook<EventPlayerHurtOther>(PlayerHurtOther);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        public override HookResult OnTakeDamagePre(CCSPlayerPawn victimPawn, CTakeDamageInfo info)
        {
            if (victimPawn == null || !victimPawn.IsValid || info == null || info.Damage <= 0f)
                return HookResult.Continue;

            var inflictorName = info.Inflictor?.Value is { IsValid: true } inf ? inf.DesignerName : string.Empty;
            if (inflictorName is "planted_c4" or "trigger_hurt")
                return HookResult.Continue;

            CCSPlayerController attacker = null;
            var attackerEnt = info.Attacker?.Value;
            if (attackerEnt != null && attackerEnt.IsValid)
            {
                var designerName = attackerEnt.DesignerName ?? string.Empty;
                if (designerName == "player" || designerName.Contains("player_pawn", StringComparison.Ordinal))
                    attacker = attackerEnt.As<CCSPlayerPawn>()?.Controller?.Value?.As<CCSPlayerController>();
                else if (designerName == "cs_player_controller")
                    attacker = attackerEnt.As<CCSPlayerController>();
            }

            if (attacker == null || !attacker.IsValid || attacker.Handle == Player?.Handle || attacker.AllyOf(Player))
                return HookResult.Continue;

            var evasionLevel = Math.Clamp(WarcraftPlayer.GetAbilityLevel(1), 0, WarcraftPlugin.MaxSkillLevel);
            if (evasionLevel > 0 && Warcraft.RollAbilityCheck(evasionLevel, 30))
            {
                var evadedAmount = Math.Max(1, (int)MathF.Ceiling(info.Damage));
                Player.PrintToChat(" " + Localizer["shadowblade.evaded", evadedAmount]);
                attacker.PrintToChat(" " + Localizer["shadowblade.evaded.attacker", Player.GetRealPlayerName()]);

                victimPawn.EmitSound("BulletBy.Subsonic", volume: 0.2f);
                var particle = Warcraft.SpawnParticle(Player.EyePosition(-50), "particles/explosions_fx/explosion_hegrenade_dirt_ground.vpcf");
                particle?.SetParent(victimPawn);
                return HookResult.Handled;
            }

            return HookResult.Continue;
        }

        private void PlayerHurt(EventPlayerHurt @event)
        {
            var attacker = @event.Attacker;
            var shadowstepLevel = Math.Clamp(WarcraftPlayer.GetAbilityLevel(0), 0, WarcraftPlugin.MaxSkillLevel);
            if (@event.DmgHealth > 0 &&
                @event.Health > 0 &&
                Player.IsAlive() &&
                attacker != null &&
                attacker.IsValid &&
                attacker.IsAlive() &&
                attacker.Handle != Player.Handle &&
                !attacker.AllyOf(Player) &&
                shadowstepLevel > 0 &&
                Warcraft.RollAbilityCheck(shadowstepLevel, 20))
            {
                if (!TryShadowstepTeleport(attacker))
                {
                    Player.PrintToChat(" " + Localizer["shadowblade.shadowstep.blocked"]);
                }
            }
        }

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            if (Warcraft.SuppressesWeaponOnHitProcs) return;
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player) || victim.Handle == Player.Handle) return;
            if (@event.DmgHealth <= 0 || !IsWeaponEligible(@event.Weapon)) return;

            var venomLevel = WarcraftPlayer.GetAbilityLevel(2);
            if (venomLevel > 0)
            {
                VenomStrikeEffect.ApplyOrRefresh(Player, victim, _venomDuration, venomLevel, VenomSourceKey);
            }
        }

        private static readonly HashSet<string> DisallowedWeapons = new(StringComparer.OrdinalIgnoreCase)
        {
            "hegrenade", "smokegrenade", "flashbang", "decoy",
            "molotov", "incgrenade", "inferno", "tagrenade", "breachcharge", "c4", "planted_c4"
        };

        internal static bool IsWeaponEligible(string weaponName)
        {
            var normalized = WeaponTypes.NormalizeName(weaponName);
            if (string.IsNullOrWhiteSpace(normalized))
                return false;

            return !DisallowedWeapons.Contains(normalized);
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            TriggerCloak(_cloakDuration);
            StartCooldown(3);
        }
    }

    internal class VenomStrikeEffect(CCSPlayerController owner, CCSPlayerController victim, float duration, int damage, string sourceKey = Shadowblade.VenomSourceKey) : WarcraftEffect(owner, duration, destroyOnDeath: false, onTickInterval: 1f)
    {
        public CCSPlayerController Victim = victim;
        internal string SourceKey { get; } = sourceKey;
        private int _damage = damage;
        private int _totalDamage;

        internal static void ApplyOrRefresh(CCSPlayerController owner, CCSPlayerController victim, float duration, int damage, string sourceKey)
        {
            var effects = WarcraftPlugin.Instance?.EffectManager?.GetEffects();
            if (effects == null)
                return;

            var refreshed = false;
            for (int i = 0; i < effects.Count; i++)
            {
                if (effects[i] is VenomStrikeEffect venom && !venom.IsRemoved && venom.Matches(owner, victim, sourceKey))
                {
                    venom.Refresh(duration, damage);
                    refreshed = true;
                }
            }

            if (!refreshed)
            {
                new VenomStrikeEffect(owner, victim, duration, damage, sourceKey).Start();
            }
        }

        internal bool Matches(CCSPlayerController owner, CCSPlayerController victim, string sourceKey)
        {
            return Owner?.Handle == owner?.Handle &&
                   Victim?.Handle == victim?.Handle &&
                   string.Equals(SourceKey, sourceKey, StringComparison.Ordinal);
        }

        private bool IsVictimValid(out CCSPlayerPawn victimPawn)
        {
            victimPawn = null;
            if (Victim == null || !Victim.TryGetAlivePawn(out victimPawn))
            {
                Destroy();
                return false;
            }
            return true;
        }

        public override void OnStart()
        {
            if (!IsVictimValid(out var pawn)) return;
            Warcraft.SpawnParticle(pawn.EyePosition(-10), "particles/critters/chicken/chicken_impact_burst_zombie.vpcf", 1);
        }

        public override void OnTick()
        {
            if (!IsVictimValid(out var pawn)) return;

            Warcraft.SpawnParticle(pawn.EyePosition(-10), "particles/critters/chicken/chicken_impact_burst_zombie.vpcf", 1);
            pawn.EmitSound("Player.DamageFall.Fem", volume: 0.2f);
            var healthBefore = pawn.Health;
            Victim.TakeDamage(_damage, Owner, KillFeedIcon.bayonet, damageType: DamageTypes.Poison, damageKind: DamageKind.DamageOverTime);
            var healthAfter = pawn.IsValid ? Math.Max(pawn.Health, 0) : 0;
            var appliedDamage = Math.Max(0, healthBefore - healthAfter);
            if (appliedDamage > 0)
            {
                if (Victim.IsValid)
                {
                    Victim.PrintToChat(" " + Localizer["shadowblade.venomstrike.victim", appliedDamage]);
                }
                if (Owner?.IsValid == true)
                {
                    var victimName = Victim.IsValid ? Victim.GetRealPlayerName() : "target";
                    Owner.PrintToChat($" {ChatColors.Gold}[Venom]{ChatColors.Default} {victimName} -{appliedDamage} HP");
                }
                _totalDamage += appliedDamage;
            }
        }

        public override void OnFinish()
        {
            if (_totalDamage > 0 && Owner?.IsValid == true)
            {
                var victimName = Victim?.IsValid == true ? Victim.GetRealPlayerName() : "target";
                Owner.PrintToChat($" {ChatColors.Green}[Venom] {ChatColors.Default}{victimName} took {_totalDamage} damage.");
            }
        }

        internal void Refresh(float duration, int damage)
        {
            Duration = duration;
            RemainingDuration = duration;
            LastTick = 0f;
            _damage = Math.Max(_damage, damage);
        }
    }

    partial class Shadowblade
    {
        private static readonly (float Distance, float HorizontalOffset)[] ShadowstepOffsets =
        [
            (-90f, 0f),
            (-75f, 25f),
            (-75f, -25f),
            (-110f, 0f)
        ];

        private static readonly Vector[] ShadowstepClearanceChecks =
        [
            new Vector(30, 0, 0),
            new Vector(-30, 0, 0),
            new Vector(0, 30, 0),
            new Vector(0, -30, 0)
        ];

        private bool TryShadowstepTeleport(CCSPlayerController attacker)
        {
            var attackerPawn = attacker.PlayerPawn?.Value;
            if (attackerPawn == null || !attackerPawn.IsValid || !TryGetAlivePawn(out var playerPawn)) return false;

            foreach (var (distance, offset) in ShadowstepOffsets)
            {
                var candidate = attacker.CalculatePositionInFront(distance, 4f, offset);
                if (!TryGetShadowstepFloor(candidate, out var teleportPos) || !HasLineOfSight(playerPawn, attackerPawn, teleportPos))
                {
                    continue;
                }

                playerPawn.Teleport(teleportPos, attackerPawn.GetEyeAngles(), Vector.Zero);
                Warcraft.SpawnParticle(playerPawn.AbsOrigin, "particles/survival_fx/danger_zone_loop_black.vpcf", 2);
                playerPawn.EmitSound("UI.PlayerPingUrgent", volume: 0.2f);

                var chance = WarcraftPlayer.GetAbilityLevel(0) * 4;
                Player.PrintToChat(" " + Localizer["shadowblade.shadowstep.chance", chance]);
                return true;
            }

            return false;
        }

        private static bool HasLineOfSight(CCSPlayerPawn playerPawn, CCSPlayerPawn attackerPawn, Vector destination)
        {
            var traceStart = destination.Clone().Add(z: 48);
            var trace = RayTracer.TraceLine(traceStart, attackerPawn.EyePosition(), ignoreEntity: playerPawn);
            return trace.Reaches(attackerPawn.Handle);
        }

        private static bool TryGetShadowstepFloor(Vector destination, out Vector teleportPos)
        {
            teleportPos = null;
            var groundCheckStart = destination.Clone().Add(z: 36);
            var groundCheckEnd = destination.Clone().Add(z: -64);
            var groundPos = Warcraft.RayTrace(groundCheckStart, groundCheckEnd);
            if (groundPos == null)
            {
                return false;
            }

            var candidatePos = groundPos.Clone().Add(z: 2f);
            var headroom = RayTracer.TraceLine(candidatePos.Clone().Add(z: 16f), candidatePos.Clone().Add(z: 72f));
            if (headroom.State != RayTracer.TraceState.Clear)
            {
                return false;
            }

            foreach (var offset in ShadowstepClearanceChecks)
            {
                var lateralStart = candidatePos.Clone().Add(z: 24);
                var lateralEnd = lateralStart.Clone().Add(x: offset.X, y: offset.Y, z: offset.Z);
                var hit = Warcraft.RayTrace(lateralStart, lateralEnd);
                if (hit != null && Distance(hit, lateralEnd) > 1f)
                {
                    return false;
                }
            }

            teleportPos = candidatePos;
            return true;
        }

        private static float Distance(Vector origin, Vector target)
        {
            var dx = origin.X - target.X;
            var dy = origin.Y - target.Y;
            var dz = origin.Z - target.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private void TriggerCloak(float duration)
        {
            var token = $"shadowblade:{Guid.NewGuid():N}";
            EffectBuilder.Run(
                Player,
                duration,
                onStart: () =>
                {
                    if (!Player.TryGetAlivePawn(out _)) return;
                    Player.PrintToCenter(Localizer["rogue.invsible"]);
                    Player.PrintToChat(" " + Localizer["shadowblade.cloak.active", 100]);
                    WarcraftInvisibilityManager.Add(Player, token, 1f);
                    Player.AdrenalineSurgeEffect(duration);
                    DerivedPlayerStateManager.SetVelocityMultiplier(Player, CloakSpeedKey, 2f);
                    DerivedPlayerStateManager.RefreshDerivedPlayerState(Player);
                },
                onFinish: () =>
                {
                    WarcraftInvisibilityManager.Remove(Player, token);
                    if (Player?.IsValid == true)
                    {
                        DerivedPlayerStateManager.RemoveContribution(Player, CloakSpeedKey);
                        DerivedPlayerStateManager.RefreshDerivedPlayerState(Player);
                    }
                    if (!Player.IsAlive()) return;
                    Player.PrintToCenter(Localizer["rogue.visible"]);
                });
        }
    }
}
