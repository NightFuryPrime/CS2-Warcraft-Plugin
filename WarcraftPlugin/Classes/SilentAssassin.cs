using System;
using System.Collections.Generic;
using System.Drawing;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Effects.Shared;

namespace WarcraftPlugin.Classes
{
    internal class SilentAssassin : WarcraftClass
    {
        private const string LightweightSpeedKey = "silent-assassin-lightweight-speed";
        private const string LightweightGravityKey = "silent-assassin-lightweight-gravity";

        public override string DisplayName => "Silent Assassin";
        public override Color DefaultColor => Color.Gray;

        public override List<string> WeaponWhitelist => ["knife", "bayonet", "c4", "defuse"];

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Shrink", "Reduce model size by 15/20/25/30/35%"),
            new WarcraftAbility("Lightweight", "Increase speed and reduce gravity"),
            new WarcraftAbility("Assassin's Blade", "40% chance to add bonus knife damage"),
            new WarcraftCooldownAbility("Ghost Walk", "Completely invisible for 3 seconds", 15f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        private const float ScaleStep = 0.05f;
        private readonly float _speedMultiplier = 0.07f;
        private readonly float _gravityMultiplier = 0.06f;
        private readonly int _knifeBonusMultiplier = 10;

        internal static float GetShrinkScale(int shrinkLevel)
        {
            if (shrinkLevel <= 0)
                return 1f;

            var clamped = Math.Clamp(shrinkLevel, 1, WarcraftPlugin.MaxSkillLevel);
            return 1f - (0.10f + ScaleStep * clamped);
        }

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventPlayerHurtOther>(PlayerHurtOther);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        public override void OnPlayerSpawned()
        {
            RunWhenPawnReady(() =>
            {
                if (Player == null || !Player.IsValid || !Player.IsAlive()) return;
                if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                var pawn = Player.PlayerPawn?.Value;
                if (pawn == null || !pawn.IsValid) return;

                // apply scale
                int shrinkLevel = WarcraftPlayer.GetAbilityLevel(0);
                if (shrinkLevel > 0)
                {
                    pawn.SetScale(GetShrinkScale(shrinkLevel));
                }

                // apply speed and gravity
                int lightweight = WarcraftPlayer.GetAbilityLevel(1);
                if (lightweight > 0)
                {
                    SetVelocityAdditive(LightweightSpeedKey, _speedMultiplier * lightweight);
                    SetGravityAdditive(LightweightGravityKey, -_gravityMultiplier * lightweight);
                    RefreshDerivedPlayerState();
                }
            });
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player)) return;
            if (Warcraft.SuppressesWeaponOnHitProcs || @event.DmgHealth <= 0) return;

            var weapon = WeaponTypes.NormalizeName(@event.Weapon);
            if (!weapon.StartsWith("knife", StringComparison.OrdinalIgnoreCase) && !weapon.Equals("bayonet", StringComparison.OrdinalIgnoreCase))
                return;

            int level = WarcraftPlayer.GetAbilityLevel(2);
            if (level <= 0) return;
            if (Warcraft.RollChance(40))
            {
                int bonus = RandomProvider.Next(1, level * _knifeBonusMultiplier + 1);
                @event.AddBonusDamage(bonus, abilityName: GetAbility(2).DisplayName);
            }
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;
            TriggerGhostWalk(3f);
            StartCooldown(3);
        }

        private void TriggerGhostWalk(float duration)
        {
            var token = $"silent-assassin:{Guid.NewGuid():N}";
            EffectBuilder.Run(
                Player,
                duration,
                onStart: () =>
                {
                    if (!Player.IsAlive()) return;

                    Player.PrintToCenter(Localizer["rogue.invsible"]);
                    WarcraftInvisibilityManager.Add(Player, token, 1f);
                    Player.AdrenalineSurgeEffect(duration);
                },
                onFinish: () =>
                {
                    WarcraftInvisibilityManager.Remove(Player, token);
                    if (!Player.IsAlive()) return;
                    Player.PrintToCenter(Localizer["rogue.visible"]);
                });
        }
    }
}
