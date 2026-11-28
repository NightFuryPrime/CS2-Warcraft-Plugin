using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;
using CounterStrikeSharp.API.Modules.Memory;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using System.Drawing;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using System.Collections.Generic;
using WarcraftPlugin.Events.ExtendedEvents;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using System;
using System.Linq;

namespace WarcraftPlugin.Classes
{
    internal class Barbarian : WarcraftClass
    {
        public override string DisplayName => "Barbarian";
        public override DefaultClassModel DefaultModel => new()
        {
            TModel = "characters/models/tm_phoenix_heavy/tm_phoenix_heavy.vmdl",
            CTModel = "characters/models/ctm_heavy/ctm_heavy.vmdl"
        };

        public override List<string> PreloadResources =>
        [
            "models/cs_italy/props/barrel/italy_barrel_wood_1.vmdl",
            "particles/explosions_fx/explosion_hegrenade_brief.vpcf"
        ];

        public override Color DefaultColor => Color.Brown;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Carnage", "Deal an extra 5/10/15/20/25 damage with shotguns."),
            new WarcraftAbility("Battle-Hardened", "Increase your health by 20/40/60/80/100."),
            new WarcraftAbility("Throwing Axe", "Chance to throw an exploding barrel when firing (3–25% per shot depending on weapon)."),
            new WarcraftCooldownAbility("Bloodlust", "For 10s gain infinite ammo, 30% more speed and constant health regen.", 50f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        private readonly int _battleHardenedHealthMultiplier = 20;
        private readonly float _bloodlustLength = 10;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventWeaponFire>(PlayerShoot);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        private void PlayerShoot(EventWeaponFire @event)
        {
            if (!TryGetAlivePawn(out var pawn)) return;

            var activeWeapon = pawn.WeaponServices?.ActiveWeapon?.Value;
            if (activeWeapon != null && activeWeapon.IsValid && activeWeapon.VData != null)
            {
                var maxClip = activeWeapon.VData.MaxClip1;
                if (maxClip <= 1) return;

                var maxChance = Math.Clamp(400 / maxClip, 3, 25); // The bigger the mag, the lower the chance, to avoid negev spam

                if (Warcraft.RollAbilityCheck(WarcraftPlayer.GetAbilityLevel(2), maxChance))
                {
                    new ThrowingAxeEffect(Player, 2).Start();
                }
            }
        }

        public override void OnPlayerSpawned()
        {
            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                Server.NextFrame(() =>
                {
                    if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                    if (!TryGetAlivePawn(out var pawn)) return;

                    var healthBonus = WarcraftPlayer.GetAbilityLevel(1) * _battleHardenedHealthMultiplier;
                    SetMaxHealthBonus("barbarian-battle-hardened", healthBonus);
                    RefreshDerivedPlayerState();
                    Player.SetHp(pawn.MaxHealth);
                });
            }
        }

        private void PlayerSpawn(EventPlayerSpawn @event) => OnPlayerSpawned();

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            new BloodlustEffect(Player, _bloodlustLength).Start();
            StartCooldown(3);
        }

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            if (Warcraft.SuppressesWeaponOnHitProcs) return;
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player) || victim.Handle == Player.Handle) return;

            var carnageLevel = WarcraftPlayer.GetAbilityLevel(0);

            if (carnageLevel > 0 && WeaponTypes.IsShotgun(@event.Weapon))
            {
                @event.AddBonusDamage(carnageLevel * 5, abilityName: GetAbility(0).DisplayName);
                var victimPawn = victim.PlayerPawn?.Value;
                if (victimPawn != null && victimPawn.IsValid && victimPawn.AbsOrigin != null)
                {
                    Warcraft.SpawnParticle(victimPawn.AbsOrigin.With(z: victimPawn.AbsOrigin.Z + 60), "particles/blood_impact/blood_impact_basic.vpcf");
                }
                victim.EmitSound("Flesh.ImpactHard", volume: 0.5f);
            }
        }
    }

    internal class ThrowingAxeEffect(CCSPlayerController owner, float duration) : WarcraftEffect(owner, duration, onTickInterval: 0.05f)
    {
        private CHEGrenadeProjectile _throwingAxe;
        private bool _hasDetonated;
        private const float BarrelDamage = 20f;
        private const float BarrelRadius = 125f;
        private Vector _lastKnownOrigin = new();

        public override void OnStart()
        {
            if (!TryGetAliveOwnerPawn(out var pawn)) { Destroy(); return; }

            _throwingAxe = Warcraft.CreateEntityByNameSafe<CHEGrenadeProjectile>("hegrenade_projectile");
            if (_throwingAxe == null) { Destroy(); return; }

            Vector velocity = Owner.CalculateVelocityAwayFromPlayer(1800);

            var rotation = new QAngle(0, pawn.GetEyeAngles().Y + 90, 0);

            _throwingAxe.Teleport(Owner.CalculatePositionInFront(10, 60), rotation, velocity);
            _throwingAxe.DispatchSpawn();
            _throwingAxe.SetModelTracked("models/cs_italy/props/barrel/italy_barrel_wood_1.vmdl", Owner);
            if (Owner.PlayerPawn != null && Owner.PlayerPawn.IsValid)
            {
                Schema.SetSchemaValue(_throwingAxe.Handle, "CBaseGrenade", "m_hThrower", Owner.PlayerPawn.Raw); //Fixes killfeed
            }

            _lastKnownOrigin = _throwingAxe.AbsOrigin.Clone();

            _throwingAxe.AcceptInput("InitializeSpawnFromWorld");
            _throwingAxe.Damage = BarrelDamage;
            _throwingAxe.DmgRadius = BarrelRadius;
            _throwingAxe.DetonateTime = float.MaxValue;

            Owner.EmitSound("Door.wood_full_open", volume: 0.5f);
        }

        public override void OnTick()
        {
            if (_hasDetonated) return;

            if (_throwingAxe == null || !_throwingAxe.IsValid)
            {
                TriggerExplosion();
                Destroy();
                return;
            }

            _lastKnownOrigin = _throwingAxe.AbsOrigin.Clone();

            if (_throwingAxe.HasEverHitEnemy || HasTouchedWorld())
            {
                TriggerExplosion();
                Destroy();
            }
        }

        public override void OnFinish()
        {
            if (RemainingDuration <= 0f)
            {
                TriggerExplosion();
                return;
            }

            var axe = _throwingAxe;
            _throwingAxe = null;
            axe?.RemoveIfValid();
        }

        private bool HasTouchedWorld()
        {
            if (_throwingAxe == null || !_throwingAxe.IsValid)
                return false;

            if ((_throwingAxe.Flags & (uint)PlayerFlags.FL_ONGROUND) != 0)
                return true;

            return _throwingAxe.AbsVelocity.Length() <= 40f;
        }

        private void TriggerExplosion()
        {
            if (_hasDetonated)
                return;

            _hasDetonated = true;

            var axe = _throwingAxe;
            _throwingAxe = null;

            Vector origin = _lastKnownOrigin?.Clone();
            if (axe != null && axe.IsValid)
            {
                origin = axe.AbsOrigin.Clone();
            }

            var attacker = Owner?.IsValid == true ? Owner : null;
            if (origin == null && attacker != null)
            {
                origin = attacker.PlayerPawn?.Value?.AbsOrigin?.Clone();
            }
            origin ??= new Vector();

            if (attacker != null)
            {
                // Spawn explosion particles and sound at the origin
                Warcraft.SpawnParticle(origin, "particles/explosions_fx/explosion_hegrenade_brief.vpcf");
                if (axe != null && axe.IsValid)
                {
                    axe.EmitSound("BaseGrenade.Explode", volume: 0.7f);
                }
                else
                {
                    Warcraft.EmitSound(attacker, "BaseGrenade.Explode");
                }

                foreach (var victim in PlayerCache.GetPlayers())
                {
                    if (victim == null || !victim.IsAlive() || victim.AllyOf(attacker))
                        continue;

                    var victimPawn = victim.PlayerPawn?.Value;
                    if (victimPawn == null || !victimPawn.IsValid)
                        continue;

                    if (Distance(victimPawn.AbsOrigin, origin) > BarrelRadius)
                        continue;

                    victim.TakeDamage(BarrelDamage, attacker, KillFeedIcon.prop_exploding_barrel);
                    attacker.PrintToChat($" {ChatColors.Gold}[Barrel]{ChatColors.Default} {victim.GetRealPlayerName()} -{BarrelDamage} HP");
                    victim.PrintToChat($" {ChatColors.Red}[Barrel]{ChatColors.Default} -{BarrelDamage} HP");
                }
            }

            // COMPLETELY REMOVE the barrel/grenade entity to prevent floating remnants
            if (axe != null && axe.IsValid)
            {
                axe.Remove();
            }
        }

        private static float Distance(Vector origin, Vector target)
        {
            var dx = origin.X - target.X;
            var dy = origin.Y - target.Y;
            var dz = origin.Z - target.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    internal class BloodlustEffect(CCSPlayerController owner, float duration) : WarcraftEffect(owner, duration)
    {
        private const float _maxSize = 1.1f;

        public override void OnStart()
        {
            if (!TryGetAliveOwnerPawn(out var pawn)) { Destroy(); return; }
            Owner.AdrenalineSurgeEffect(Duration);
            SetVelocityMultiplier(Owner, 1.3f);
            RefreshPlayerState(Owner);
            pawn.SetColor(Color.IndianRed);
            pawn.SetScale(_maxSize);
            Owner.EmitSound("BaseGrenade.JumpThrowM", volume: 0.5f);
        }

        public override void OnTick()
        {
            if (!TryGetAliveOwnerPawn(out var pawn)) return;

            //Refill ammo
            var activeWeapon = pawn.WeaponServices?.ActiveWeapon?.Value;
            if (activeWeapon != null && activeWeapon.IsValid)
            {
                var vdata = activeWeapon.GetVData<CBasePlayerWeaponVData>();
                if (vdata != null && vdata.MaxClip1 > 0 && activeWeapon.Clip1 < vdata.MaxClip1)
                {
                    activeWeapon.Clip1 = vdata.MaxClip1;
                    Warcraft.SafeSetStateChanged(activeWeapon, "CBasePlayerWeapon", "m_iClip1");
                }
            }

            //Regenerate health
            if (pawn.Health < pawn.MaxHealth)
            {
                Owner.SetHp(pawn.Health + 1);
            }

        }

        public override void OnFinish()
        {
            if (Owner?.IsValid == true)
            {
                RemoveStateContributions(Owner);
                RefreshPlayerState(Owner);
                var finishPawn = Owner.PlayerPawn?.Value;
                if (finishPawn != null && finishPawn.IsValid)
                {
                    finishPawn.HealthShotBoostExpirationTime = 0f;
                    Warcraft.SafeSetStateChanged(finishPawn, "CCSPlayerPawn", "m_flHealthShotBoostExpirationTime");
                }
            }

            if (!TryGetAliveOwnerPawn(out var pawn)) return;
            Owner.GetWarcraftPlayer()?.GetClass()?.SetDefaultAppearance();
            pawn.SetScale(1);
        }
    }
}
