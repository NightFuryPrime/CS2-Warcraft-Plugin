using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Effects.Shared;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Classes
{
    internal class Hammerstorm : WarcraftClass
    {
        private const string WarcrySpeedKey = "hammerstorm-warcry";
        private const string WarcryHealthKey = "hammerstorm-warcry-hp";
        private bool _godStrength;
        private int _godStrengthDamage;
        private bool _isProcessingCleave;
        public override string DisplayName => "Hammerstorm";
        public override Color DefaultColor => Color.Gold;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Storm Bolt", "25% chance to stun enemies near your target."),
            new WarcraftAbility("Great Cleave", "25% chance to splash damage to nearby enemies."),
            new WarcraftAbility("Warcry", "Gain bonus health and movement speed."),
            new WarcraftCooldownAbility("Gods Strength", "Increase damage by 25% for 6s", 15f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        internal static int GetWarcryHealthBonus(int level)
        {
            return level <= 0 ? 0 : 10 + (Math.Clamp(level, 1, 5) - 1) * 5;
        }

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventPlayerSpawn>(PlayerSpawn);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        public override void OnPlayerSpawned()
        {
            Server.NextFrame(() =>
            {
                if (Player.GetWarcraftPlayer()?.GetClass() != this || !TryGetAlivePawn(out var pawn)) return;

                var level = WarcraftPlayer.GetAbilityLevel(2);
                if (level > 0)
                {
                    var healthBonus = GetWarcryHealthBonus(level);
                    SetMaxHealthBonus(WarcryHealthKey, healthBonus);
                    SetVelocityAdditive(WarcrySpeedKey, 0.06f + (level * 0.03f));
                    RefreshDerivedPlayerState();
                    Player.SetHp(pawn.MaxHealth);
                }
                else
                {
                    RemoveDerivedContribution(WarcryHealthKey);
                    RemoveDerivedContribution(WarcrySpeedKey);
                    RefreshDerivedPlayerState();
                }
            });
        }

        private void PlayerSpawn(EventPlayerSpawn @event) => OnPlayerSpawned();

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            if (_isProcessingCleave || Warcraft.SuppressesWeaponOnHitProcs) return;

            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player) || victim.Handle == Player.Handle) return;
            if (@event.DmgHealth <= 0) return;

            var victimPawn = victim.PlayerPawn?.Value;
            if (victimPawn == null || !victimPawn.IsValid) return;
            var victimOrigin = victimPawn.AbsOrigin.Clone();

            var stormLevel = WarcraftPlayer.GetAbilityLevel(0);
            if (stormLevel > 0 && Warcraft.RollChance(25))
            {
                var radius = 50 + 10 * stormLevel;
                var stunned = 0;
                var abilityName = GetAbility(0).DisplayName;
                foreach (var enemy in PlayerCache.GetPlayers())
                {
                    if (enemy == null || !enemy.IsAlive() || enemy.AllyOf(Player))
                        continue;

                    var enemyPawn = enemy.PlayerPawn?.Value;
                    if (enemyPawn == null || !enemyPawn.IsValid || enemyPawn.AbsOrigin == null) continue;

                    if ((enemyPawn.AbsOrigin - victimOrigin).Length() <= radius)
                    {
                        enemy.Stun(0.3f, Player, null);
                        stunned++;
                    }
                }

                if (stunned > 0)
                {
                    Player.PrintToChat($" {ChatColors.Gold}[Storm Bolt]{ChatColors.Default} stunned {stunned} enemies.");
                }

                if (victimPawn.IsValid)
                {
                    var particle = Warcraft.SpawnParticle(victim.EyePosition(-20), "particles/ui/ui_experience_award_innerpoint.vpcf", 1);
                    particle?.SetParent(victimPawn);
                }
            }

            var cleaveLevel = WarcraftPlayer.GetAbilityLevel(1);
            if (cleaveLevel > 0 && Warcraft.RollChance(25))
            {
                var splashPct = 0.1f + 0.05f * cleaveLevel;
                const float radius = 150f;
                float totalBonus = 0;
                var abilityName = GetAbility(1).DisplayName;
                var bonus = @event.DmgHealth * splashPct;

                if (bonus > 0)
                {
                    _isProcessingCleave = true;
                    try
                    {
                        foreach (var enemy in PlayerCache.GetPlayers())
                        {
                            if (enemy == null || !enemy.IsAlive() || enemy.AllyOf(Player) || enemy.Handle == victim.Handle)
                                continue;

                            var enemyPawn = enemy.PlayerPawn?.Value;
                            if (enemyPawn == null || !enemyPawn.IsValid || enemyPawn.AbsOrigin == null) continue;

                            if ((enemyPawn.AbsOrigin - victimOrigin).Length() <= radius)
                            {
                                enemy.TakeDamage(bonus, Player, KillFeedIcon.hammer, abilityName: null, damageKind: DamageKind.Cleave);
                                totalBonus += bonus;
                            }
                        }
                    }
                    finally
                    {
                        _isProcessingCleave = false;
                    }
                }

                if (totalBonus > 0)
                {
                    Player.PrintToChat($" {ChatColors.Gold}[Great Cleave]{ChatColors.Default} dealt {MathF.Round(totalBonus, 1)} bonus damage.");
                }

                if (victimPawn.IsValid)
                {
                    var particle = Warcraft.SpawnParticle(victim.EyePosition(-20), "particles/explosions_fx/explosion_hegrenade_water_ripple.vpcf", 1);
                    particle?.SetParent(victimPawn);
                }
            }

            if (_godStrength)
            {
                var extra = (int)(@event.DmgHealth * 0.25f);
                if (extra > 0)
                {
                    @event.AddBonusDamage(extra, abilityName: GetAbility(3).DisplayName);
                    _godStrengthDamage += extra;
                }
            }
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            new GodsStrengthEffect(this, Player, 6f).Start();
            StartCooldown(3);
        }

        internal class GodsStrengthEffect(Hammerstorm cls, CCSPlayerController owner, float duration) : WarcraftEffect(owner, duration)
        {
            private readonly Hammerstorm _class = cls;
            private CParticleSystem _particle;

            public override void OnStart()
            {
                if (!TryGetAliveOwnerPawn(out var ownerPawn))
                {
                    Destroy();
                    return;
                }

                _class._godStrength = true;
                _class._godStrengthDamage = 0;
                Owner.Blind(Duration - 3, Color.FromArgb(50, 255, 20, 0));

                _particle = Warcraft.SpawnParticle(Owner.EyePosition(-20), "particles/maps/de_dust/dust_burning_engine_fire_glow.vpcf", Duration);
                _particle?.SetParent(ownerPawn);
            }

            public override void OnTick() { }

            public override void OnFinish()
            {
                _class._godStrength = false;
                if (Owner?.IsValid == true)
                {
                    if (_class._godStrengthDamage > 0)
                    {
                        Owner.PrintToChat($" {ChatColors.Gold}[Gods Strength]{ChatColors.Default} added {_class._godStrengthDamage} bonus damage.");
                    }
                    Owner.Unblind();
                }
                _particle.RemoveIfValid();
            }
        }
    }
}
