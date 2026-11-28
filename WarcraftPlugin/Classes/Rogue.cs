using System;
using System.Drawing;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Effects.Shared;
using System.Collections.Generic;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Diagnostics;
using CounterStrikeSharp.API;

namespace WarcraftPlugin.Classes
{
    internal class Rogue : WarcraftClass
    {
        private const string BladeDanceSpeedKey = "rogue-blade-dance";
        private const string SmokebombSpeedKey = "rogue-smokebomb";
        private bool _isPlayerInvulnerable;
        private bool _pendingSmokebombRespawn;
        private Timer _smokebombTimer;
        private WarcraftEffect _activeStealthEffect;

        public override string DisplayName => "Rogue";
        public override Color DefaultColor => Color.DarkViolet;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Stealth", "Become partially invisible for 1/2/3/4/5 seconds, when killing someone."),
            new WarcraftAbility("Sneak Attack", "When you hit an enemy in the back, you do an aditional 5/10/15/20/25 damage."),
            new WarcraftAbility("Blade Dance", "Knifing grants 12/24/36/48/60 bonus damage and up to 10-50% more speed."),
            new WarcraftCooldownAbility("Smokebomb", "When nearing death, you will automatically drop a smokebomb, letting you cheat death.", 50f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventPlayerDeath>(PlayerDeath, HookMode.Pre)
                .Hook<EventPlayerKilledOther>(PlayerKilledOther)
                .Hook<EventItemEquip>(PlayerItemEquip)
                .Hook<EventPlayerSpawn>(PlayerSpawn);
        }

        public override void OnPlayerSpawned()
        {
            RemoveDerivedContribution(BladeDanceSpeedKey);
            if (!_pendingSmokebombRespawn)
            {
                _smokebombTimer?.Kill();
                _smokebombTimer = null;
                _isPlayerInvulnerable = false;
                RemoveDerivedContribution(SmokebombSpeedKey);
            }
            RefreshDerivedPlayerState();
        }

        public override void OnPlayerDisconnected()
        {
            _smokebombTimer?.Kill();
            _smokebombTimer = null;
            _isPlayerInvulnerable = false;
            _pendingSmokebombRespawn = false;
        }

        public override void PlayerChangingToAnotherRace()
        {
            _smokebombTimer?.Kill();
            _smokebombTimer = null;
            _isPlayerInvulnerable = false;
            _pendingSmokebombRespawn = false;
            base.PlayerChangingToAnotherRace();
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        public override HookResult OnTakeDamagePre(CCSPlayerPawn victimPawn, CTakeDamageInfo info)
        {
            if (victimPawn == null || !victimPawn.IsValid || info == null || info.Damage <= 0f)
                return HookResult.Continue;

            var inflictorName = info.Inflictor?.Value is { IsValid: true } inf ? inf.DesignerName : string.Empty;
            if (inflictorName is "trigger_hurt" or "planted_c4")
                return HookResult.Continue;

            if (_isPlayerInvulnerable)
            {
                using var debug = DebugTrace.Begin(Player, this);
                debug.Log(DebugCategory.Abilities, "rogue.smokebomb", "prevented", "damage_prevented", new(Ability: 3));
                return HookResult.Handled;
            }

            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3))
                return HookResult.Continue;

            var conservativeEffectiveDamage = victimPawn.ArmorValue > 0 ? info.Damage * 0.85f : info.Damage;
            if (conservativeEffectiveDamage < victimPawn.Health)
                return HookResult.Continue;

            using var activation = DebugTrace.Begin(Player, this);
            var smokeOrigin = victimPawn.AbsOrigin?.Clone();
            StartCooldown(3);
            _isPlayerInvulnerable = true;
            ApplySmokebombState(smokeOrigin, teleportToOrigin: false, null);
            activation.Log(DebugCategory.Abilities, "rogue.smokebomb", "activated", "lethal_hit_intercepted", new(Ability: 3));
            return HookResult.Handled;
        }

        private void PlayerDeath(EventPlayerDeath @event)
        {
            if (_isPlayerInvulnerable || WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3))
                return;
            if (Player?.IsValid != true || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                return;
            if (@event.Weapon is "trigger_hurt" or "planted_c4" or "world")
                return;

            var pawn = Player.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid)
                return;

            var smokePosition = pawn.AbsOrigin?.Clone();
            var smokeAngles = pawn.GetEyeAngles();

            _pendingSmokebombRespawn = true;
            StartCooldown(3);
            _isPlayerInvulnerable = true;

            Server.NextFrame(() =>
            {
                if (Player?.IsValid != true || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist) || Player.GetWarcraftPlayer()?.GetClass() != this)
                {
                    _pendingSmokebombRespawn = false;
                    _isPlayerInvulnerable = false;
                    return;
                }

                Player.Respawn();
                Server.NextFrame(() => RunWhenPawnReady(() => ApplySmokebombState(smokePosition, teleportToOrigin: true, smokeAngles)));
            });
        }

        private void ApplySmokebombState(Vector smokePosition, bool teleportToOrigin, QAngle restoreAngles)
        {
            _pendingSmokebombRespawn = false;
            if (!Player.TryGetAlivePawn(out var pawn))
            {
                _isPlayerInvulnerable = false;
                return;
            }
            _isPlayerInvulnerable = true;

            if (teleportToOrigin && smokePosition != null)
            {
                pawn.Teleport(smokePosition, restoreAngles ?? pawn.GetEyeAngles(), Vector.Zero);
            }

            Player.SetHp(1);
            SetVelocityMultiplier(SmokebombSpeedKey, 0f);
            RefreshDerivedPlayerState();
            TriggerInvisibility(5);

            var smokeOrigin = smokePosition?.Clone() ?? pawn.AbsOrigin.Clone();
            var smoke = Warcraft.SpawnInstantSmoke(smokeOrigin, pawn, Color.Black);
            if (smoke == null)
            {
                PersistentLogger.Warn(nameof(Rogue), $"Smokebomb failed to create smoke for '{Player.GetRealPlayerName()}'.");
            }

            if (!Player.IsBot)
            {
                Player.ExecuteClientCommand("slot3"); // pull out knife
            }

            Warcraft.SpawnParticle(smokeOrigin.Clone().Add(z: 20), "particles/maps/de_house/house_fireplace.vpcf", 3);

            _smokebombTimer?.Kill();
            _smokebombTimer = WarcraftPlugin.Instance.AddTimer(2f, () =>
            {
                _smokebombTimer = null;
                _isPlayerInvulnerable = false;
                if (Player?.IsValid != true || Player.GetWarcraftPlayer()?.GetClass() != this ||
                    !Player.TryGetAlivePawn(out var currentPawn) || currentPawn.Handle != pawn.Handle)
                    return;

                RemoveDerivedContribution(SmokebombSpeedKey);
                RefreshDerivedPlayerState();
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        private void PlayerItemEquip(EventItemEquip @event)
        {
            if (!TryGetActiveWeapon(out var activeWeapon))
            {
                RemoveDerivedContribution(BladeDanceSpeedKey);
                RefreshDerivedPlayerState();
                return;
            }

            if (WeaponTypes.IsKnife(activeWeapon.DesignerName))
            {
                SetVelocityAdditive(BladeDanceSpeedKey, 0.1f * WarcraftPlayer.GetAbilityLevel(2));
            }
            else
            {
                RemoveDerivedContribution(BladeDanceSpeedKey);
            }

            RefreshDerivedPlayerState();
        }

        private void SetInvisible()
        {
            var duration = WarcraftPlayer.GetAbilityLevel(0);
            if (duration <= 0)
                return;

            TriggerInvisibility(duration);
        }

        private void PlayerKilledOther(EventPlayerKilledOther @event)
        {
            var victim = @event.Userid;
            if (victim == null || !victim.IsValid || victim.AllyOf(Player) || victim.Handle == Player.Handle)
                return;

            if (WarcraftPlayer.GetAbilityLevel(0) > 0)
            {
                SetInvisible();
            }
        }

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            if (Warcraft.SuppressesWeaponOnHitProcs) return;
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player) || victim.Handle == Player.Handle) return;

            if (WarcraftPlayer.GetAbilityLevel(2) > 0) BladeDanceDamage(@event);
            if (WarcraftPlayer.GetAbilityLevel(1) > 0) Backstab(@event);
        }

        private void BladeDanceDamage(EventPlayerHurtOther @event)
        {
            if (WeaponTypes.IsKnife(@event.Weapon))
            {
                var damageBonus = WarcraftPlayer.GetAbilityLevel(2) * 12;
                @event.AddBonusDamage(damageBonus, abilityName: GetAbility(2).DisplayName);
                Player.EmitSound("Player.GhostKnifeSwish", volume: 0.2f);
            }
        }

        internal static bool IsAttackFromBehind(Vector attackerOrigin, float attackerYaw, Vector victimOrigin, float victimYaw)
        {
            if (attackerOrigin == null || victimOrigin == null)
                return false;

            return IsAttackFromBehind(
                attackerOrigin.X,
                attackerOrigin.Y,
                attackerYaw,
                victimOrigin.X,
                victimOrigin.Y,
                victimYaw);
        }

        internal static bool IsAttackFromBehind(
            float attackerX,
            float attackerY,
            float attackerYaw,
            float victimX,
            float victimY,
            float victimYaw)
        {
            if (Geometry.AngleDeltaDegrees(attackerYaw, victimYaw) > 55f)
                return false;

            var dx = attackerX - victimX;
            var dy = attackerY - victimY;
            var planarLength = MathF.Sqrt(dx * dx + dy * dy);
            if (planarLength <= 0.001f)
                return false;

            var victimRad = victimYaw * MathF.PI / 180f;
            var victimForwardX = MathF.Cos(victimRad);
            var victimForwardY = MathF.Sin(victimRad);

            var toAttackerX = dx / planarLength;
            var toAttackerY = dy / planarLength;
            var dot = victimForwardX * toAttackerX + victimForwardY * toAttackerY;
            return dot < -0.35f;
        }

        private void Backstab(EventPlayerHurtOther eventPlayerHurt)
        {
            var attackerPawn = eventPlayerHurt.Attacker?.PlayerPawn?.Value;
            var victimPawn = eventPlayerHurt.Userid?.PlayerPawn?.Value;
            if (attackerPawn == null || !attackerPawn.IsValid || attackerPawn.AbsOrigin == null ||
                victimPawn == null || !victimPawn.IsValid || victimPawn.AbsOrigin == null)
                return;

            var attackerAngle = attackerPawn.GetEyeAngles().Y;
            var victimAngle = victimPawn.GetEyeAngles().Y;

            if (IsAttackFromBehind(attackerPawn.AbsOrigin, attackerAngle, victimPawn.AbsOrigin, victimAngle))
            {
                var damageBonus = WarcraftPlayer.GetAbilityLevel(1) * 5;
                eventPlayerHurt.AddBonusDamage(damageBonus, abilityName: GetAbility(1).DisplayName);
                var victimPawnForParticle = eventPlayerHurt.Userid?.PlayerPawn?.Value;
                if (victimPawnForParticle != null && victimPawnForParticle.IsValid)
                {
                    Warcraft.SpawnParticle(victimPawnForParticle.AbsOrigin.Clone().Add(z: 85), "particles/overhead_icon_fx/radio_voice_flash.vpcf", 1);
                }
            }
        }

        private void TriggerInvisibility(float duration)
        {
            if (_activeStealthEffect != null && !_activeStealthEffect.IsRemoved && _activeStealthEffect.RemainingDuration > 0f)
            {
                var extended = MathF.Max(_activeStealthEffect.RemainingDuration, duration);
                _activeStealthEffect.Duration = extended;
                _activeStealthEffect.RemainingDuration = extended;
                Player.AdrenalineSurgeEffect(extended);
                return;
            }

            var token = $"rogue:{Guid.NewGuid():N}";
            DelegateEffect effect = null;
            effect = new DelegateEffect(
                Player,
                duration,
                onStart: () =>
                {
                    if (!Player.IsAlive()) return;
                    Player.PrintToCenter(Localizer["rogue.invsible"]);
                    WarcraftInvisibilityManager.Add(Player, token, 1f);
                    Player.AdrenalineSurgeEffect(duration);
                },
                onTick: null,
                onFinish: () =>
                {
                    if (ReferenceEquals(_activeStealthEffect, effect))
                        _activeStealthEffect = null;
                    WarcraftInvisibilityManager.Remove(Player, token);
                    if (!Player.IsAlive()) return;
                    Player.PrintToCenter(Localizer["rogue.visible"]);
                },
                destroyOnDeath: true,
                destroyOnRoundEnd: true,
                destroyOnChangingRace: true,
                destroyOnDisconnect: true,
                destroyOnSpawn: true,
                finishOnDestroy: true,
                onTickInterval: 0f);
            _activeStealthEffect = effect;
            effect.Start();
        }
    }
}
