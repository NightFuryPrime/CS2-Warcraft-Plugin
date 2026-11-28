using System;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Helpers;
using CounterStrikeSharp.API;
using System.Linq;
using WarcraftPlugin.Models;
using System.Drawing;
using System.Collections.Generic;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;

namespace WarcraftPlugin.Classes
{
    internal class Paladin : WarcraftClass
    {
        private bool _hasUsedDivineResurrection = false;
        private const double DivineResurrectionChance = 0.8;
        internal bool HasUsedDivineResurrection => _hasUsedDivineResurrection;

        public override string DisplayName => "Paladin";
        public override Color DefaultColor => Color.Yellow;

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Healing Aura", "Heal allies within 200/300/400/500/600 units for 1/2/3/4/5 HP every few seconds."),
            new WarcraftAbility("Holy Shield", "Gain an additional 20/40/60/80/100 armor."),
            new WarcraftAbility("Smite", "15/30/45/60/75% chance to strip enemy armor for 5/10/15/20/25 points."),
            new WarcraftCooldownAbility("Divine Resurrection", "80% chance to instantly revive a fallen ally (once per round on success). Cooldown: 60s", 60f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventRoundStart>(RoundStart);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        private void RoundStart(EventRoundStart start)
        {
            _hasUsedDivineResurrection = false;
        }

        public override void OnPlayerSpawned()
        {
            if (WarcraftPlayer.GetAbilityLevel(0) > 0)
            {
                new HealingAuraEffect(Player, 5f).Start();
            }

            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                Warcraft.NextFrameIfAlive(Player, (player, _) =>
                {
                    if (player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;
                    var wcPlayer = player.GetWarcraftPlayer();
                    if (wcPlayer?.GetClass() is not Paladin) return;
                    var shieldLevel = wcPlayer.GetAbilityLevel(1);
                    if (shieldLevel <= 0) return;

                    player.GiveWeapon<CBasePlayerWeapon>("item_assaultsuit");
                    var armorBonus = shieldLevel * 20;
                    player.SetArmor(100 + armorBonus);
                    player.PrintToChat($" {ChatColors.Blue}+{armorBonus} armor {ChatColors.Gold}[{GetAbility(1).DisplayName}]");
                });
            }
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            if (_hasUsedDivineResurrection)
            {
                Player.PrintToChat($" {Localizer["paladin.revive.used"]}");
                return;
            }

            var playerToRevive = GetRandomFallenAlly();
            if (playerToRevive == null)
            {
                Player.PrintToChat(" " + Localizer["paladin.revive.none"]);
                return;
            }

            StartCooldown(3);

            if (!Warcraft.RollChance((float)(DivineResurrectionChance * 100)))
            {
                Player.PrintToChat($" {Localizer["paladin.revive.fail"]}");
                return;
            }

            if (DivineResurrection(playerToRevive))
            {
                _hasUsedDivineResurrection = true;
            }
        }

        private CCSPlayerController GetRandomFallenAlly()
        {
            var deadTeamPlayers = PlayerCache.GetPlayers()
                .Where(x => BotControl.IsValidReviveTarget(Player, x))
                .ToList();

            if (!deadTeamPlayers.Any())
                return null;

            int randomIndex = RandomProvider.Next(deadTeamPlayers.Count);
            return deadTeamPlayers[randomIndex];
        }

        private bool DivineResurrection(CCSPlayerController playerToRevive)
        {
            if (!BotControl.IsValidReviveTarget(Player, playerToRevive))
            {
                Player.PrintToChat(" " + Localizer["paladin.revive.none"]);
                return false;
            }

            // Check if there are any players on the same team
            //Revive
            playerToRevive.Respawn();

            Server.NextFrame(() =>
            {
                if (playerToRevive.TryGetAlivePawn(out var targetPawn) && Player.TryGetAlivePawn(out var ownerPawn))
                {
                    if (TryResolveSafeRevivePosition(Player, ownerPawn, out var revivePos))
                    {
                        targetPawn.Teleport(revivePos, ownerPawn.GetEyeAngles(), Vector.Zero);
                    }
                }
            });

            playerToRevive.PrintToChat(" " + Localizer["paladin.revive"]);
            foreach (var x in PlayerCache.GetPlayers())
            {
                if (x == null || !x.IsValid) continue;
                x.PrintToChat(" " + Localizer["paladin.revive.other", playerToRevive.GetRealPlayerName(), Player.GetRealPlayerName()]);
            }

            return true;
        }

        internal static bool TryResolveSafeRevivePosition(CCSPlayerController caster, CCSPlayerPawn casterPawn, out Vector safePosition)
        {
            safePosition = null;
            if (caster == null || !caster.IsValid || casterPawn == null || !casterPawn.IsValid || casterPawn.AbsOrigin == null)
                return false;

            var start = casterPawn.AbsOrigin.Clone().Add(z: 36f);
            var candidate = caster.CalculatePositionInFront(50f, 5f);
            var checkEnd = candidate.Clone().Add(z: 31f);

            var trace = RayTracer.TraceLine(start, checkEnd, casterPawn);
            if (trace.State != RayTracer.TraceState.Clear)
                return false;

            var groundTrace = RayTracer.TraceLine(checkEnd, candidate.Clone().Add(z: -64f), casterPawn);
            if (groundTrace.State != RayTracer.TraceState.Hit || groundTrace.End == null)
                return false;

            var resolved = groundTrace.End.Clone().Add(z: 5f);
            var midCenter = resolved.Clone().Add(z: 36f);
            var headCheck = resolved.Clone().Add(z: 72f);

            if (RayTracer.TraceLine(resolved, headCheck, casterPawn).State != RayTracer.TraceState.Clear ||
                RayTracer.TraceLine(midCenter, midCenter.Clone().Add(x: 16f), casterPawn).State != RayTracer.TraceState.Clear ||
                RayTracer.TraceLine(midCenter, midCenter.Clone().Add(x: -16f), casterPawn).State != RayTracer.TraceState.Clear ||
                RayTracer.TraceLine(midCenter, midCenter.Clone().Add(y: 16f), casterPawn).State != RayTracer.TraceState.Clear ||
                RayTracer.TraceLine(midCenter, midCenter.Clone().Add(y: -16f), casterPawn).State != RayTracer.TraceState.Clear)
            {
                return false;
            }

            safePosition = resolved;
            return true;
        }

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive()) return;
            if (victim.AllyOf(Player) || Warcraft.SuppressesWeaponOnHitProcs || @event.DmgHealth <= 0) return;

            var victimPawn = victim.PlayerPawn?.Value;
            if (victimPawn == null || !victimPawn.IsValid || victimPawn.AbsOrigin == null) return;

            //Smite
            if (victimPawn.ArmorValue > 0 && Warcraft.RollAbilityCheck(WarcraftPlayer.GetAbilityLevel(2), 75))
            {
                @event.AddBonusDamage(0, WarcraftPlayer.GetAbilityLevel(2) * 5, abilityName: GetAbility(2).DisplayName);
                Warcraft.SpawnParticle(victimPawn.AbsOrigin.Clone().Add(z: 40), "particles/survival_fx/gas_cannister_impact_child_flash.vpcf", 1);
                victim.EmitSound("Weapon_Taser.Hit", volume: 0.1f);
            }
        }

        internal class HealingAuraEffect(CCSPlayerController owner, float onTickInterval) : WarcraftEffect(owner, onTickInterval: onTickInterval)
        {
            public override void OnStart() { }
            public override void OnTick()
            {
                if (!TryGetAliveOwnerPawn(out var ownerPawn) || ownerPawn.AbsOrigin == null)
                    return;

                var wcPlayer = Owner.GetWarcraftPlayer();
                if (wcPlayer == null)
                    return;

                var currentAbilityLevel = wcPlayer.GetAbilityLevel(0);
                if (currentAbilityLevel <= 0)
                    return;

                var auraRadius = currentAbilityLevel * 100f + 100f;
                var auraRadiusSq = auraRadius * auraRadius;
                var origin = ownerPawn.AbsOrigin;

                foreach (var player in PlayerCache.GetPlayers())
                {
                    if (player == null || !player.IsValid || !player.IsAlive() || !player.AllyOf(Owner)) continue;
                    var playerPawn = player.PlayerPawn?.Value;
                    if (playerPawn == null || !playerPawn.IsValid || playerPawn.AbsOrigin == null || playerPawn.Health >= playerPawn.MaxHealth)
                        continue;

                    var dx = playerPawn.AbsOrigin.X - origin.X;
                    var dy = playerPawn.AbsOrigin.Y - origin.Y;
                    var dz = playerPawn.AbsOrigin.Z - origin.Z;
                    if (dx * dx + dy * dy + dz * dz <= auraRadiusSq)
                    {
                        player.Heal(currentAbilityLevel, healer: Owner);
                        Warcraft.SpawnParticle(playerPawn.AbsOrigin.Clone().Add(z: 40), "particles/ui/ammohealthcenter/ui_hud_kill_burn_fire.vpcf", 1);
                    }
                }
            }
            public override void OnFinish() { }
        }
    }
}
