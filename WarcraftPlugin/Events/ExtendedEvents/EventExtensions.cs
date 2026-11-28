using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API;
using System;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Events.ExtendedEvents
{
    public static class EventExtensions
    {
        /// <summary>
        /// Inflicts bonus damage to the player.
        /// </summary>
        public static void AddBonusDamage(this EventPlayerHurtOther @event, int damageHealth, int damageArmor = 0, KillFeedIcon? killFeedIcon = null, string abilityName = null)
        {
            if (damageHealth <= 0 && damageArmor <= 0)
                return;

            var victim = @event.Userid;
            var attacker = @event.Attacker;
            var victimPawn = victim?.PlayerPawn?.Value;
            if (victim != null && victim.IsAlive() && victimPawn != null && victimPawn.IsValid)
            {
                var projectedHealth = victimPawn.Health - damageHealth;
                if (projectedHealth <= 0 && damageHealth > 0)
                {
                    if (damageArmor > 0)
                    {
                        victimPawn.ArmorValue = Math.Max(0, victimPawn.ArmorValue - damageArmor);
                        Warcraft.SafeSetStateChanged(victimPawn, "CCSPlayerPawn", "m_ArmorValue");
                    }

                    victim.TakeDamage(damageHealth, attacker, killFeedIcon, abilityName: abilityName, damageKind: DamageKind.AbilityDirect);
                    return;
                }

                if (damageHealth > 0)
                {
                    victimPawn.Health = projectedHealth;
                    Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iHealth");
                    @event.DmgHealth += damageHealth;
                }

                if (damageArmor > 0)
                {
                    victimPawn.ArmorValue = Math.Max(0, victimPawn.ArmorValue - damageArmor);
                    Warcraft.SafeSetStateChanged(victimPawn, "CCSPlayerPawn", "m_ArmorValue");
                    @event.DmgArmor += damageArmor;
                }

                var attackerClass = attacker?.GetWarcraftPlayer()?.GetClass();
                if (killFeedIcon != null)
                {
                    attackerClass?.SetKillFeedIcon(null);
                }

                if (string.IsNullOrEmpty(abilityName))
                    return;

                if (damageHealth > 0)
                {
                    if (attacker?.IsValid == true)
                        attacker.PrintToChat($" {WarcraftPlugin.Instance.Localizer["bonus.damage.health.attacker", damageHealth, abilityName]}");
                    if (victim.IsValid)
                        victim.PrintToChat($" {WarcraftPlugin.Instance.Localizer["bonus.damage.health.victim", damageHealth, abilityName]}");
                }

                if (damageArmor > 0)
                {
                    if (attacker?.IsValid == true)
                        attacker.PrintToChat($" {WarcraftPlugin.Instance.Localizer["bonus.damage.armor.attacker", damageArmor, abilityName]}");
                    if (victim.IsValid)
                        victim.PrintToChat($" {WarcraftPlugin.Instance.Localizer["bonus.damage.armor.victim", damageArmor, abilityName]}");
                }
            }
        }

        /// <summary>
        /// Ignores incoming damage to a still-alive player, clamped safely to MaxHealth so uncapped DmgHealth never overheals or resurrects.
        /// </summary>
        public static void IgnoreDamage(this EventPlayerHurt @event, int? healthDamageToIgnore = null, int? armorDamageToIgnore = null)
        {
            var victim = @event.Userid;
            if (victim == null || !victim.IsValid || !victim.PawnIsAlive)
                return;

            var victimPawn = victim.PlayerPawn?.Value;
            if (victimPawn == null || !victimPawn.IsValid || victimPawn.Health <= 0)
                return;

            int ignoredHealthDamage = Math.Clamp(healthDamageToIgnore ?? @event.DmgHealth, 0, Math.Max(0, @event.DmgHealth));
            int ignoredArmorDamage = Math.Clamp(armorDamageToIgnore ?? @event.DmgArmor, 0, Math.Max(0, @event.DmgArmor));

            if (ignoredHealthDamage > 0)
            {
                var maxHealth = Math.Max(100, victimPawn.MaxHealth);
                victimPawn.Health = Math.Min(maxHealth, victimPawn.Health + ignoredHealthDamage);
                Warcraft.SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iHealth");
                @event.DmgHealth = Math.Max(0, @event.DmgHealth - ignoredHealthDamage);
            }

            if (ignoredArmorDamage > 0)
            {
                victimPawn.ArmorValue = Math.Min(200, victimPawn.ArmorValue + ignoredArmorDamage);
                Warcraft.SafeSetStateChanged(victimPawn, "CCSPlayerPawn", "m_ArmorValue");
                @event.DmgArmor = Math.Max(0, @event.DmgArmor - ignoredArmorDamage);
            }
        }
    }
}
