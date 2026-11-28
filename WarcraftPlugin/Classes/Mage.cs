using System;
using System.Drawing;
using CounterStrikeSharp.API.Core;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Models;
using System.Linq;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using System.Collections.Generic;
using WarcraftPlugin.Events.ExtendedEvents;
using CounterStrikeSharp.API.Modules.Entities;

namespace WarcraftPlugin.Classes
{
    internal class Mage : WarcraftClass
    {
        public override string DisplayName => "Mage";
        public override Color DefaultColor => Color.Blue;

        public override List<string> PreloadResources =>
        [
            "models/weapons/w_muzzlefireshape.vmdl"
        ];

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Fireball", "Infuses molotovs with fire magic, causing a huge explosion on impact (40/80/120/160/200 damage)."),
            new WarcraftAbility("Ice Beam", "5/10/15/20/25% chance to freeze enemies in place for 0.75s."),
            new WarcraftAbility("Mana Shield", "Regenerates 1 armor every 5/2.5/1.7/1.3/1s."),
            new WarcraftCooldownAbility("Arcane Dash", "Dash rapidly in the direction you're aiming.", 20f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        private static readonly float[] ManaShieldIntervals = [0f, 5f, 2.5f, 1.7f, 1.3f, 1f];
        private const string FireballCustomName = "Fireball";
        private const int ArcaneDashForce = 1800;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventMolotovDetonate>(MolotovDetonate)
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventPlayerDeath>(PlayerDeath)
                .Hook<EventGrenadeThrown>(GrenadeThrown)
                .Hook<EventItemEquip>(ItemEquip);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        public override void PlayerChangingToAnotherRace()
        {
            ResetFireballMolotovs();
            base.PlayerChangingToAnotherRace();
        }

        private void PerformArcaneDash()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3))
                return;

            using var debug = DebugTrace.Begin(Player, this);
            if (!TryGetAlivePawn(out var pawn) || pawn.AbsOrigin == null)
            {
                debug.Log(DebugCategory.Abilities, "mage.arcane_dash", "rejected", "pawn_unavailable", new(Ability: 3));
                return;
            }

            var dashVelocity = Player.CalculateVelocityAwayFromPlayer(ArcaneDashForce);
            dashVelocity.Z = Math.Max(pawn.AbsVelocity.Z, dashVelocity.Z + 150f);
            pawn.ApplyVelocity(dashVelocity);
            debug.Log(DebugCategory.Abilities, "mage.arcane_dash", "activated", "launch_requested", new(Ability: 3));

            StartCooldown(3);
            Player.DropWeaponByDesignerName("weapon_c4");

            Player.EmitSound("UIPanorama.equip_musicKit", volume: 0.5f);
            var origin = pawn.AbsOrigin.Clone();
            Warcraft.SpawnParticle(origin.Clone().Add(z: 20), "particles/ui/ui_electric_exp_glow.vpcf", 3);
            Warcraft.SpawnParticle(origin, "particles/explosions_fx/explosion_smokegrenade_distort.vpcf", 2);
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;
            PerformArcaneDash();
        }

        public override void OnPlayerSpawned()
        {
            ResetFireballMolotovs();
            if (!Player.IsValid || !Player.IsAlive() || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                return;

            //Mana shield
            var manaShieldLevel = WarcraftPlayer.GetAbilityLevel(2);
            if (manaShieldLevel > 0)
            {
                var intervalIndex = Math.Clamp(manaShieldLevel, 1, WarcraftPlugin.MaxSkillLevel);
                var regenArmorRate = ManaShieldIntervals[intervalIndex];
                new ManaShieldEffect(Player, regenArmorRate).Start();
            }

            //Fireball
            if (WarcraftPlayer.GetAbilityLevel(0) > 0)
            {
                Warcraft.NextFrameIfAlive(Player, (player, _) =>
                {
                    if (player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                        return;
                    if (player.GetWarcraftPlayer()?.GetClass() is not Mage || player.GetWarcraftPlayer().GetAbilityLevel(0) <= 0)
                        return;

                    var molotov = player.GiveWeapon<CBasePlayerWeapon>("weapon_molotov");
                    if (molotov?.AttributeManager?.Item != null)
                    {
                        molotov.AttributeManager.Item.CustomName = FireballCustomName;
                    }
                });
            }
        }

        private void PlayerSpawn(EventPlayerSpawn @event) => OnPlayerSpawned();

        private void PlayerDeath(EventPlayerDeath @event) => ResetFireballMolotovs();

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive()) return;
            if (victim.AllyOf(Player) || Warcraft.SuppressesWeaponOnHitProcs || @event.DmgHealth <= 0) return;

            if (Warcraft.RollAbilityCheck(WarcraftPlayer.GetAbilityLevel(1), 25))
            {
                FreezeEffect.ApplyOrRefresh(Player, 0.75f, victim);
            }
        }

        private void GrenadeThrown(EventGrenadeThrown thrown)
        {
            if (WarcraftPlayer.GetAbilityLevel(0) > 0 && (thrown.Weapon == "molotov" || thrown.Weapon == "incgrenade"))
            {
                var throwerPawn = Player?.PlayerPawn?.Value;
                if (throwerPawn == null || !throwerPawn.IsValid) return;

                var molotov = Utilities.FindAllEntitiesByDesignerName<CMolotovProjectile>("molotov_projectile")
                    .Where(x => x != null && x.IsValid && x.Thrower?.Value?.Handle == throwerPawn.Handle)
                    .OrderByDescending(x => x.CreateTime).FirstOrDefault();

                if (molotov == null) return;

                molotov.SetModelTracked("models/weapons/w_muzzlefireshape.vmdl", Player);
                molotov.SetColor(Color.OrangeRed);

                var particle = Warcraft.SpawnParticle(molotov.AbsOrigin, "particles/inferno_fx/molotov_fire01.vpcf");
                particle?.SetParent(molotov);

                Vector velocity = Player.CalculateVelocityAwayFromPlayer(1800);
                molotov.Teleport(Player.CalculatePositionInFront(10, 60), molotov.AbsRotation, velocity);
            }
        }

        private void MolotovDetonate(EventMolotovDetonate @event)
        {
            if (@event.Userid?.Handle != Player?.Handle) return;

            var abilityLevel = WarcraftPlayer.GetAbilityLevel(0);
            if (abilityLevel <= 0) return;

            var baseDamage = abilityLevel * 40f;
            var radius = abilityLevel * 100f;
            var origin = new Vector(@event.X, @event.Y, @event.Z);

            foreach (var enemy in PlayerCache.GetPlayers())
            {
                if (!enemy.IsAlive() || enemy.AllyOf(Player)) continue;
                var pawn = enemy.PlayerPawn?.Value;
                if (pawn == null || !pawn.IsValid || pawn.AbsOrigin == null) continue;

                var dx = pawn.AbsOrigin.X - origin.X;
                var dy = pawn.AbsOrigin.Y - origin.Y;
                var dz = pawn.AbsOrigin.Z - origin.Z;
                var distance = MathF.Sqrt(dx * dx + dy * dy + dz * dz);

                if (distance > radius) continue;

                var falloff = 1f - (distance / radius);
                var damage = Math.Max(5, (int)(baseDamage * falloff));
                enemy.TakeDamage(damage, Player, KillFeedIcon.molotov, damageKind: DamageKind.AbilityDirect);
            }

            Warcraft.SpawnParticle(origin.Clone().Add(z: 10), "particles/survival_fx/gas_cannister_impact.vpcf");
            Warcraft.SpawnParticle(origin, "particles/ui/ui_electric_exp_glow.vpcf");
        }

        private void ItemEquip(EventItemEquip equip)
        {
            if (Player == null || !Player.IsValid || equip.Userid?.Handle != Player.Handle) return;
            if (WarcraftPlayer.GetAbilityLevel(0) <= 0) return;

            var activeWeapon = Player?.PlayerPawn?.Value?.WeaponServices?.ActiveWeapon?.Value;
            if ((activeWeapon?.DesignerName == "weapon_molotov" || activeWeapon?.DesignerName == "weapon_incgrenade") &&
                activeWeapon.AttributeManager?.Item != null)
            {
                activeWeapon.AttributeManager.Item.CustomName = FireballCustomName;
            }
        }

        private void ResetFireballMolotovs()
        {
            if (Player == null || !Player.IsValid) return;
            var myWeapons = Player.PlayerPawn?.Value?.WeaponServices?.MyWeapons;
            if (myWeapons == null) return;

            foreach (var weaponHandle in myWeapons)
            {
                var weapon = weaponHandle?.Value;
                if (weapon != null && weapon.IsValid && weapon.AttributeManager?.Item?.CustomName == FireballCustomName)
                {
                    weapon.AttributeManager.Item.CustomName = string.Empty;
                }
            }
        }
    }

    internal class ManaShieldEffect(CCSPlayerController owner, float onTickInterval) : WarcraftEffect(owner, onTickInterval: Math.Max(0.25f, onTickInterval))
    {
        public override void OnStart()
        {
            Warcraft.NextFrameIfAlive(Owner, (player, pawn) =>
            {
                if (player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;
                if (player.GetWarcraftPlayer()?.GetClass() is not Mage) return;
                if (pawn.ArmorValue == 0)
                {
                    player.GiveWeapon<CBasePlayerWeapon>("item_assaultsuit");
                    player.SetArmor(1);
                }
            });
        }

        public override void OnTick()
        {
            if (!TryGetAliveOwnerPawn(out var pawn)) return;

            if (pawn.ArmorValue < 100)
            {
                Owner.SetArmor(pawn.ArmorValue + 1);
            }
        }

        public override void OnFinish() { }
    }

    internal class FreezeEffect(CCSPlayerController caster, float duration, CCSPlayerController target) : WarcraftEffect(target, duration)
    {
        private CCSPlayerController _caster = caster;

        internal static void ApplyOrRefresh(CCSPlayerController caster, float duration, CCSPlayerController target)
        {
            var effects = WarcraftPlugin.Instance?.EffectManager?.GetEffects();
            if (effects != null)
            {
                for (int i = 0; i < effects.Count; i++)
                {
                    if (effects[i] is FreezeEffect existing && !existing.IsRemoved && existing.Owner?.Handle == target?.Handle)
                    {
                        existing.Duration = duration;
                        existing.RemainingDuration = MathF.Max(existing.RemainingDuration, duration);
                        existing.LastTick = 0f;
                        existing._caster = caster;
                        if (caster?.IsAlive() == true && target.TryGetAlivePawn(out var refreshedPawn))
                        {
                            Warcraft.DrawLaserBetween(caster.EyePosition(-10), target.EyePosition(-10), Color.Cyan);
                            if (!WarcraftInvisibilityManager.IsInvisible(target))
                            {
                                refreshedPawn.SetColor(Color.Cyan);
                            }
                        }
                        return;
                    }
                }
            }

            new FreezeEffect(caster, duration, target).Start();
        }

        public override void OnStart()
        {
            if (!TryGetAliveOwnerPawn(out var targetPawn)) { Destroy(); return; }
            Owner.PrintToChat(" " + Localizer["mage.frozen"]);
            SetMaxSpeedMultiplier(Owner, 0f, "freeze");
            SetVelocityMultiplier(Owner, 0f, "freeze");
            RefreshPlayerState(Owner);

            if (_caster?.IsAlive() == true)
            {
                Warcraft.DrawLaserBetween(_caster.EyePosition(-10), Owner.EyePosition(-10), Color.Cyan);
            }

            if (!WarcraftInvisibilityManager.IsInvisible(Owner))
            {
                targetPawn.SetColor(Color.Cyan);
            }
        }

        public override void OnTick() { }

        public override void OnFinish()
        {
            if (Owner?.IsValid == true)
            {
                RemoveStateContributions(Owner, "freeze");
                RefreshPlayerState(Owner);
                if (Owner.PawnIsAlive && !WarcraftInvisibilityManager.IsInvisible(Owner))
                {
                    Owner.GetWarcraftPlayer()?.GetClass()?.SetDefaultAppearance();
                }
            }
        }
    }
}
