using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Classes
{
    internal class DeathWeaver : WarcraftClass
    {
        public override string DisplayName => "Death Weaver";
        public override Color DefaultColor => Color.MediumPurple;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Cripple", "33% chance to slow an enemy for 1/1.5/2/2.5/3 seconds."),
            new WarcraftAbility("Unholy Frenzy", "25% chance to deal 10/20/30/40/50% bonus damage."),
            new WarcraftAbility("Necromancer Master", "50/62/75/88/100% chance to spawn with an assault rifle."),
            new WarcraftCooldownAbility("Raise Skeleton", "80% chance to revive a fallen ally. Cooldown: 60s", 60f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        private const float CrippleMinDuration = 1f;
        private const float CrippleDurationStep = 0.5f;
        private const float CrippleMaxDuration = 3f;
        private static readonly int[] RifleSpawnChanceByLevel = { 0, 50, 62, 75, 88, 100 };
        private const double RaiseSkeletonChance = 0.8;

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
            var level = WarcraftPlayer.GetAbilityLevel(2);
            if (level <= 0) return;

            var chanceIndex = Math.Clamp(level, 0, RifleSpawnChanceByLevel.Length - 1);
            var chance = RifleSpawnChanceByLevel[chanceIndex];
            if (Warcraft.RollChance(chance))
            {
                Warcraft.NextFrameIfAlive(Player, (player, _) =>
                {
                    if (player.GetWarcraftPlayer()?.GetClass() is not DeathWeaver) return;
                    if (player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;
                    if (player.GetWeaponBySlot(gear_slot_t.GEAR_SLOT_RIFLE) != null) return;

                    string weapon = player.Team == CsTeam.CounterTerrorist ? "weapon_m4a1" : "weapon_ak47";
                    var gun = player.GiveWeapon<CCSWeaponBaseGun>(weapon);
                    gun?.SetColor(Color.Red);
                    if (gun != null)
                    {
                        player.PrintToChat(" " + Localizer["death_weaver.spawn.rifle"]);
                    }
                });
            }
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void PlayerHurtOther(EventPlayerHurtOther hurt)
        {
            var attacker = hurt.Attacker;
            var victim = hurt.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive()) return;
            if (victim.AllyOf(Player) || Warcraft.SuppressesWeaponOnHitProcs || hurt.DmgHealth <= 0) return;

            var crippleLevel = WarcraftPlayer.GetAbilityLevel(0);
            if (crippleLevel > 0 && Warcraft.RollChance(33))
            {
                var duration = MathF.Min(CrippleMaxDuration, CrippleMinDuration + (Math.Max(crippleLevel, 1) - 1) * CrippleDurationStep);
                CrippleEffect.ApplyOrRefresh(Player, victim, duration);
            }

            var frenzyLevel = WarcraftPlayer.GetAbilityLevel(1);
            if (frenzyLevel > 0 && Warcraft.RollChance(25))
            {
                var bonusDamage = (int)(hurt.DmgHealth * (0.1f * frenzyLevel));
                if (bonusDamage > 0)
                {
                    hurt.AddBonusDamage(bonusDamage, abilityName: GetAbility(1).DisplayName);
                }
            }
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            var deadTeamPlayers = PlayerCache.GetPlayers()
                .Where(x => BotControl.IsValidReviveTarget(Player, x))
                .ToList();
            if (!deadTeamPlayers.Any())
            {
                Player.PrintToChat(" " + Localizer["death_weaver.revive.none"]);
                return;
            }

            StartCooldown(3);

            if (!Warcraft.RollChance((float)(RaiseSkeletonChance * 100)))
            {
                Player.PrintToChat($" {Localizer["death_weaver.revive.fail"]}");
                return;
            }

            var playerToRevive = deadTeamPlayers[RandomProvider.Next(deadTeamPlayers.Count)];
            playerToRevive.Respawn();

            Server.NextFrame(() =>
            {
                if (!playerToRevive.TryGetAlivePawn(out var targetPawn) || !Player.TryGetAlivePawn(out var ownerPawn))
                    return;

                if (Paladin.TryResolveSafeRevivePosition(Player, ownerPawn, out var revivePos))
                {
                    targetPawn.Teleport(revivePos, ownerPawn.GetEyeAngles(), Vector.Zero);
                }

                var particle = Warcraft.SpawnParticle(playerToRevive.EyePosition(-60), "particles/explosions_fx/explosion_smokegrenade_init.vpcf", 2);
                particle?.SetParent(targetPawn);
            });

            playerToRevive.PrintToChat(" " + Localizer["death_weaver.revive"]);
            foreach (var x in PlayerCache.GetPlayers())
            {
                if (x == null || !x.IsValid) continue;
                x.PrintToChat(" " + Localizer["death_weaver.revive.other", playerToRevive.GetRealPlayerName(), Player.GetRealPlayerName()]);
            }
        }

        internal class CrippleEffect(CCSPlayerController attacker, CCSPlayerController victim, float duration) : WarcraftEffect(victim, duration)
        {
            private readonly CCSPlayerController _attacker = attacker;
            private CParticleSystem _particle;

            internal static void ApplyOrRefresh(CCSPlayerController attacker, CCSPlayerController victim, float duration)
            {
                if (victim == null || !victim.IsValid) return;

                var effects = WarcraftPlugin.Instance?.EffectManager?.GetEffects();
                if (effects != null)
                {
                    for (int i = 0; i < effects.Count; i++)
                    {
                        if (effects[i] is CrippleEffect existing && !existing.IsRemoved && existing.Owner?.Handle == victim.Handle)
                        {
                            existing.Duration = duration;
                            existing.RemainingDuration = MathF.Max(existing.RemainingDuration, duration);
                            existing.LastTick = 0f;
                            return;
                        }
                    }
                }

                new CrippleEffect(attacker, victim, duration).Start();
            }

            public override void OnStart()
            {
                if (!TryGetAliveOwnerPawn(out var victimPawn)) { Destroy(); return; }
                SetMaxSpeedMultiplier(Owner, 0.7f, "cripple");
                SetVelocityMultiplier(Owner, 0.7f, "cripple");
                RefreshPlayerState(Owner);

                var attackerName = _attacker?.IsValid == true ? _attacker.GetRealPlayerName() : string.Empty;
                if (_attacker?.IsValid == true)
                {
                    _attacker.PrintToChat($" {Localizer["death_weaver.cripple", Owner.GetRealPlayerName()]}");
                }
                Owner.PrintToChat($" {Localizer["death_weaver.cripple.victim", attackerName]}");

                _particle = Warcraft.SpawnParticle(victimPawn.AbsOrigin, "particles/water_impact/water_foam_01c.vpcf", Duration);
                _particle?.SetParent(victimPawn);
            }

            public override void OnTick()
            {
                if (!Owner.IsAlive()) { Destroy(); return; }
            }

            public override void OnFinish()
            {
                if (Owner?.IsValid == true)
                {
                    RemoveStateContributions(Owner, "cripple");
                    RefreshPlayerState(Owner);
                }
                _particle.RemoveIfValid();
            }
        }
    }
}
