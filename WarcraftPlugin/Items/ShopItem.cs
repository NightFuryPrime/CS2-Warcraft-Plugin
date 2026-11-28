using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Localization;
using System;
using System.Drawing;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.lang;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Items;

internal readonly record struct PreDamageContext(
    CCSPlayerController Victim,
    CCSPlayerPawn VictimPawn,
    CCSPlayerController Attacker,
    CTakeDamageInfo Info,
    bool IsEnemyAttacker,
    bool IsWeaponHit,
    bool IsWorldOrBomb);

internal abstract class ShopItem
{
    private string _cachedInternalName;

    [Configurable]
    internal bool IsDisabled { get; set; } = false;

    protected abstract string Name { get; }
    protected abstract FormattableString Description { get; }

    internal static IStringLocalizer Localizer => WarcraftPlugin.Instance?.Localizer;
    internal string InternalName => _cachedInternalName ??= Name.Replace(" ", "_").ToLowerInvariant();

    internal string LocalizedName
    {
        get
        {
            var key = $"item.{InternalName}.name";
            return Localizer != null && Localizer.Exists(key) ? Localizer[key] : Name;
        }
    }

    internal string LocalizedDescription
    {
        get
        {
            var key = $"item.{InternalName}.description";
            if (Localizer != null && Localizer.Exists(key))
            {
                try
                {
                    var args = Description.GetArguments();
                    var roundedArgs = new object[args.Length];
                    for (int i = 0; i < args.Length; i++)
                    {
                        roundedArgs[i] = args[i] switch
                        {
                            float f => Math.Round(f, 1),
                            double d => Math.Round(d, 1),
                            _ => args[i]
                        };
                    }
                    return Localizer[key, roundedArgs];
                }
                catch (FormatException)
                {
                    return Description.ToString();
                }
            }

            return Description.ToString();
        }
    }

    [Configurable]
    internal abstract int Price { get; set; }

    /// <summary>
    /// Indicates whether the item should be consumed instantly on purchase.
    /// Instant items are not stored in the player's inventory.
    /// </summary>
    internal virtual bool IsInstant => false;

    /// <summary>
    /// Priority order for victim defensive hooks (lower runs first: Evasion -> Reduction -> Reflection).
    /// </summary>
    internal virtual int DefensiveOrder => 100;

    /// <summary>
    /// The display color of the item.
    /// </summary>
    internal virtual Color Color { get; set; } = Color.White; // Default: white

    internal virtual bool CanPurchase(WarcraftPlayer wcPlayer, out string failureMessage)
    {
        failureMessage = null;
        return true;
    }

    internal abstract void Apply(CCSPlayerController player);

    internal virtual HookResult OnTakeDamagePre(in PreDamageContext context) => HookResult.Continue;
    internal virtual void OnPlayerHurtOther(EventPlayerHurtOther @event) { }
    internal virtual void OnPlayerHurt(EventPlayerHurt @event) { }

    internal ShopItem Clone()
    {
        return (ShopItem)MemberwiseClone();
    }
}

[AttributeUsage(AttributeTargets.Property)]
public class Configurable : Attribute { }
