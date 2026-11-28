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
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Classes
{
    internal class SacredWarrior : WarcraftClass
    {
        private sealed class LifeBreakTarget
        {
            public CCSPlayerController Player { get; init; }
            public CCSPlayerPawn Pawn { get; init; }
        }

        public override string DisplayName => "Sacred Warrior";
        public override Color DefaultColor => Color.Orange;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Inner Vitality", "Passively recover 1/2/3/4/5 HP. When below 40% you heal twice as fast"),
            new WarcraftAbility("Burning Spear", "Lose 5% max HP, but set enemies ablaze. Deals 1/2/3/4/5 DPS for 3 seconds. Stacks 3 times"),
            new WarcraftAbility("Berserkers Blood", "Gain 1/2/3/4/5% move speed for each 7 percent of your health missing"),
            new WarcraftCooldownAbility("Life Break", "Damage yourself (20% of max HP) to deal a great amount of damage (40% of victim's max HP)", 40f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventRoundEnd>(RoundEnd);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        private void RoundEnd(EventRoundEnd end)
        {
            // Clean up all effects when round ends
            WarcraftPlugin.Instance.EffectManager.DestroyEffects(Player, EffectDestroyFlags.OnRoundEnd);
        }

        public override void OnPlayerSpawned()
        {
            RunWhenPawnReady(() =>
            {
                if (!Player.IsValid || !Player.IsAlive() || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                    return;
                if (Player.GetWarcraftPlayer()?.GetClass() != this)
                    return;

                var vitality = WarcraftPlayer.GetAbilityLevel(0);
                if (vitality > 0)
                {
                    new InnerVitalityEffect(Player, vitality).Start();
                }

                var berserker = WarcraftPlayer.GetAbilityLevel(2);
                if (berserker > 0)
                {
                    new BerserkersBloodEffect(Player, berserker).Start();
                }
            });
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            if (Warcraft.SuppressesWeaponOnHitProcs || Warcraft.ActiveScriptedDamageKind != null) return;
            if (@event.Weapon is "hegrenade" or "molotov" or "incgrenade" or "inferno") return;

            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player) || victim.Handle == Player.Handle) return;
            if (@event.DmgHealth <= 0) return;

            var level = WarcraftPlayer.GetAbilityLevel(1);
            if (level > 0)
            {
                var allEffects = WarcraftPlugin.Instance.EffectManager.GetEffects();
                int activeCount = 0;
                BurningSpearEffect oldest = null;

                for (int i = 0; i < allEffects.Count; i++)
                {
                    if (allEffects[i] is BurningSpearEffect spear &&
                        !spear.IsRemoved &&
                        spear.Victim?.Handle == victim.Handle &&
                        spear.Owner?.Handle == Player.Handle)
                    {
                        activeCount++;
                        if (oldest == null || spear.RemainingDuration < oldest.RemainingDuration)
                        {
                            oldest = spear;
                        }
                    }
                }

                if (activeCount >= 3 && oldest != null)
                {
                    oldest.Destroy();
                    activeCount--;
                }

                new BurningSpearEffect(Player, victim, 3f, level, activeCount + 1).Start();

                if (TryGetAlivePawn(out var pawn) && pawn.Health > 1)
                {
                    var burnCost = Math.Max(1, (int)(pawn.MaxHealth * 0.05f));
                    Player.SetHp(Math.Max(1, pawn.Health - burnCost));
                }
            }
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;
            using var debug = DebugTrace.Begin(Player, this);

            var trace = Player.RayTrace();
            var target = trace == null ? null : FindTargetNearTrace(trace);
            target ??= FindTargetInAimCone();
            if (target == null)
            {
                debug.Log(DebugCategory.Abilities, "sacred_warrior.life_break", "rejected", "no_target", new(Ability: 3));
                Player.PrintToChat($" {Localizer["effect.no.target", GetAbility(3).DisplayName]}");
                return;
            }

            if (!TryGetAlivePawn(out var pawn)) return;
            var targetPlayer = target.Player;
            if (!targetPlayer.TryGetAlivePawn(out var targetPawn)) return;
            var selfDamage = (int)(pawn.MaxHealth * 0.2f);
            var damage = (int)(targetPawn.MaxHealth * 0.4f);

            if (pawn.Health <= selfDamage)
            {
                debug.Log(DebugCategory.Abilities, "sacred_warrior.life_break", "rejected", "insufficient_health", new(Ability: 3));
                Player.PrintToChat($" {Localizer["sacred_warrior.lifebreak.nohp"]}");
                return;
            }

            var targetHealthBefore = targetPawn.Health;

            targetPlayer.TakeDamage(damage, Player, KillFeedIcon.inferno);
            var targetHealthAfter = targetPawn.IsValid ? Math.Max(0, targetPawn.Health) : 0;
            var dealt = Math.Max(0, targetHealthBefore - targetHealthAfter);
            if (debug.Includes(DebugCategory.Abilities))
                debug.Log(DebugCategory.Abilities, "sacred_warrior.life_break", dealt > 0 ? "applied" : "returned",
                    dealt > 0 ? "target_health_changed" : "no_observed_damage",
                    new(Ability: 3, Target: targetPlayer.IsValid ? (int)targetPlayer.Index : null,
                        Before: targetHealthBefore, After: targetHealthAfter));
            var self = 0;
            if (TryGetAlivePawn(out var currentPawn))
            {
                var nextHp = Math.Max(1, currentPawn.Health - selfDamage);
                self = Math.Max(0, currentPawn.Health - nextHp);
                Player.SetHp(nextHp);
            }

            if (TryGetAlivePawn(out var updatedPawn))
            {
                Warcraft.SpawnParticle(updatedPawn.AbsOrigin, "particles/inferno_fx/firework_crate_ground_low_02.vpcf", 1);
                if (targetPlayer.TryGetAlivePawn(out var updatedTargetPawn))
                {
                    Warcraft.DrawLaserBetween(Player.EyePosition(-10), targetPlayer.EyePosition(-10), Color.DarkOrange);
                    Warcraft.SpawnParticle(updatedTargetPawn.AbsOrigin, "particles/explosions_fx/explosion_hegrenade.vpcf", 1);
                }
            }
            Player.PrintToChat($" {ChatColors.Green}Life Break dealt {dealt} damage and cost {self} HP.");
            if (dealt > 0 && targetPlayer.IsValid)
                targetPlayer.PrintToChat($" {ChatColors.Red}Life Break hit you for {dealt} damage.");
            StartCooldown(3);
        }

        private LifeBreakTarget FindTargetNearTrace(Vector trace)
        {
            if (!TryGetAlivePawn(out var ownerPawn) || ownerPawn.AbsOrigin == null)
                return null;

            return PlayerCache.GetPlayers()
                .Where(p => p != null && p.IsValid && p.IsAlive() && !p.AllyOf(Player) && !WarcraftInvisibilityManager.IsInvisible(p))
                .Select(p => new { Player = p, Pawn = p.PlayerPawn?.Value })
                .Where(x => x.Pawn != null && x.Pawn.IsValid && x.Pawn.AbsOrigin != null && Warcraft.Distance(ownerPawn.AbsOrigin, x.Pawn.AbsOrigin) <= 1200f)
                .OrderBy(x => Warcraft.Distance(x.Pawn.AbsOrigin, trace))
                .FirstOrDefault(x => x.Pawn.CollisionBox().Contains(trace) ||
                                     Warcraft.Distance(x.Pawn.AbsOrigin, trace) <= 50) is { } target
                ? new LifeBreakTarget { Player = target.Player, Pawn = target.Pawn }
                : null;
        }

        private LifeBreakTarget FindTargetInAimCone()
        {
            if (!TryGetAlivePawn(out var pawn))
                return null;

            var eye = Player.EyePosition();
            var forward = Warcraft.GetForwardVector(pawn.GetEyeAngles());

            LifeBreakTarget bestTarget = null;
            float bestDot = -1f;
            float bestDistance = float.MaxValue;

            foreach (var candidate in PlayerCache.GetPlayers())
            {
                if (candidate == null || !candidate.IsAlive() || candidate.AllyOf(Player) || WarcraftInvisibilityManager.IsInvisible(candidate))
                    continue;

                var candidatePawn = candidate.PlayerPawn?.Value;
                if (candidatePawn == null || !candidatePawn.IsValid)
                    continue;

                var targetEye = candidatePawn.EyePosition();
                var dx = targetEye.X - eye.X;
                var dy = targetEye.Y - eye.Y;
                var dz = targetEye.Z - eye.Z;
                var distance = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                if (distance <= 0f || distance > 1000f)
                    continue;

                var dot = ((dx / distance) * forward.X) + ((dy / distance) * forward.Y) + ((dz / distance) * forward.Z);
                if (dot < 0.92f)
                    continue;

                if (!RayTracer.TraceLine(eye, targetEye, ignoreEntity: pawn).Reaches(candidatePawn.Handle))
                    continue;

                if (dot > bestDot || (Math.Abs(dot - bestDot) < 0.001f && distance < bestDistance))
                {
                    bestDot = dot;
                    bestDistance = distance;
                    bestTarget = new LifeBreakTarget { Player = candidate, Pawn = candidatePawn };
                }
            }

            return bestTarget;
        }
    }

    // Heal should occur every 3 seconds instead of every second
    internal class InnerVitalityEffect(CCSPlayerController owner, int abilityLevel) : WarcraftEffect(owner, destroyOnDeath: true, onTickInterval: 3f)
    {
        public override void OnStart() { }
        public override void OnTick()
        {
            if (!TryGetAliveOwnerPawn(out var pawn)) return;

            int heal = abilityLevel;
            if (pawn.Health < pawn.MaxHealth * 0.4f) heal *= 2;
            if (pawn.Health < pawn.MaxHealth)
            {
                Owner.SetHp(Math.Min(pawn.Health + heal, pawn.MaxHealth));
            }
        }
        public override void OnFinish() { }
    }

    internal class BurningSpearEffect(CCSPlayerController owner, CCSPlayerController victim, float duration, int damage, int stack)
        : WarcraftEffect(owner, duration, destroyOnDeath: false, onTickInterval: 1f)
    {
        public CCSPlayerController Victim = victim;
        private CParticleSystem _particle;
        private int _totalDamage;
        private readonly int _tickDamage = damage;
        private readonly int _stackNumber = Math.Clamp(stack, 1, 3);

        public override void OnStart()
        {
            if (Victim.IsAlive())
            {
                if (Owner?.IsValid == true)
                    Owner.PrintToChat($" {Localizer["sacred_warrior.burningspear", Victim.GetRealPlayerName()]}");
                Victim.PrintToChat($" {Localizer["sacred_warrior.burningspear.victim", Owner?.IsValid == true ? Owner.GetRealPlayerName() : "Sacred Warrior"]}");

                var victimPawn = Victim.PlayerPawn?.Value;
                if (victimPawn != null && victimPawn.IsValid)
                {
                    _particle = Warcraft.SpawnParticle(victimPawn.AbsOrigin, "particles/burning_fx/barrel_burning_engine_fire_static.vpcf", Duration);
                    _particle?.SetParent(victimPawn);
                }
            }
        }
        public override void OnTick()
        {
            if (Victim == null || !Victim.IsAlive()) { Destroy(); return; }
            var victimPawn = Victim.PlayerPawn?.Value;
            if (victimPawn == null || !victimPawn.IsValid) { Destroy(); return; }

            var hpBefore = victimPawn.Health;
            Victim.TakeDamage(_tickDamage, Owner, KillFeedIcon.inferno, abilityName: null, damageKind: DamageKind.DamageOverTime);
            var hpAfter = victimPawn.IsValid ? Math.Max(0, victimPawn.Health) : 0;
            var applied = Math.Max(0, hpBefore - hpAfter);
            _totalDamage += applied;
            if (applied > 0 && Owner?.IsValid == true)
            {
                var victimName = Victim.IsValid ? Victim.GetRealPlayerName() : "target";
                Owner.PrintToChat($" {ChatColors.Gold}[Burning Spear]{ChatColors.Default} {victimName} (Stack {_stackNumber}) -{applied} HP");
            }
            if (applied > 0 && Victim.IsValid)
            {
                Victim.PrintToChat($" {ChatColors.Red}[Burning Spear]{ChatColors.Default} -{applied} HP (Stack {_stackNumber})");
            }
        }
        public override void OnFinish()
        {
            _particle.RemoveIfValid();
            if (_totalDamage > 0 && Owner?.IsValid == true)
            {
                var victimName = Victim?.IsValid == true ? Victim.GetRealPlayerName() : "target";
                Owner.PrintToChat($" {ChatColors.Gold}[Burning Spear]{ChatColors.Default} {victimName} took {_totalDamage} damage.");
            }
        }
    }

    internal class BerserkersBloodEffect(CCSPlayerController owner, int level) : WarcraftEffect(owner, destroyOnDeath: true, onTickInterval: 0.5f)
    {
        private float _lastAppliedSpeed = -1f;

        public override void OnStart() { }
        public override void OnTick()
        {
            if (!TryGetAliveOwnerPawn(out var pawn) || pawn.MaxHealth <= 0) return;

            float missing = Math.Clamp((pawn.MaxHealth - pawn.Health) / (float)pawn.MaxHealth, 0f, 1f);
            float stacks = missing / 0.07f;
            float speed = 1f + level * 0.01f * stacks;
            if (MathF.Abs(speed - _lastAppliedSpeed) < 0.005f)
                return;

            _lastAppliedSpeed = speed;
            SetVelocityMultiplier(Owner, speed, "berserk");
            RefreshPlayerState(Owner);
        }
        public override void OnFinish()
        {
            if (Owner?.IsValid == true)
            {
                RemoveStateContributions(Owner, "berserk");
                RefreshPlayerState(Owner);
            }
        }
    }
}
