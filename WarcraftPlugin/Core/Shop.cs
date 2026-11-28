using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using WarcraftPlugin.Items;

namespace WarcraftPlugin.Core
{
    internal static class Shop
    {
        internal static readonly List<ShopItem> Items;
        internal static readonly Dictionary<string, Dictionary<string, object>> BaselineProperties;

        static Shop()
        {
            Items =
            [
                new BootsOfSpeed(),
                new SockOfFeathers(),
                new RingOfRegeneration(),
                new MaskOfDeath(),
                new AmuletOfTheCat(),
                new DaggerOfVenom(),
                new MoneySiphonScepter(),
                new OrbOfFrost(),
                new TalismanOfEvasion(),
                new AmuletOfVitality(),
                new GlovesOfWrath(),
                new GlovesOfCloud(),
                new GlovesOfDazzle(),
                new TomeOfExperience(),
                new TomeOfGambling(),
                new WeaponInsurance(),
                new BladeMail(),
                new DeathboundBulwark()
            ];

            BaselineProperties = Items.GetConfigurableProperties();
        }

        internal static Dictionary<string, Dictionary<string, object>> CreateDefaultItemOverrides()
        {
            var copy = new Dictionary<string, Dictionary<string, object>>(BaselineProperties.Count);
            foreach (var (itemName, props) in BaselineProperties)
            {
                copy[itemName] = new Dictionary<string, object>(props);
            }

            return copy;
        }
    }

    internal static class ShopItemExtensions
    {
        private static readonly JsonSerializerOptions OverrideJsonOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };

        internal static void ApplyOverrides(this List<ShopItem> items, Config config)
        {
            if (items == null)
                return;

            if (ReferenceEquals(items, Shop.Items) && Shop.BaselineProperties != null)
            {
                foreach (var item in items)
                {
                    if (item == null || !Shop.BaselineProperties.TryGetValue(item.InternalName, out var baseline))
                        continue;

                    foreach (var entry in baseline)
                    {
                        var prop = item.GetType().GetProperty(entry.Key, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (prop != null && prop.CanWrite && Attribute.IsDefined(prop, typeof(Configurable)))
                        {
                            prop.SetValue(item, entry.Value);
                        }
                    }
                }
            }

            if (config?.ItemOverrides != null)
            {
                foreach (var item in items)
                {
                    if (item == null)
                        continue;

                    if (config.ItemOverrides.TryGetValue(item.InternalName, out var overrides))
                    {
                        foreach (var overrideEntry in overrides)
                        {
                            var property = item.GetType().GetProperty(overrideEntry.Key, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (property != null && property.CanRead && property.CanWrite && Attribute.IsDefined(property, typeof(Configurable)))
                            {
                                try
                                {
                                    var oldValue = property.GetValue(item);
                                    object newValue;

                                    if (overrideEntry.Value is JsonElement jsonElement)
                                    {
                                        newValue = JsonSerializer.Deserialize(jsonElement, property.PropertyType, OverrideJsonOptions);
                                    }
                                    else
                                    {
                                        newValue = Convert.ChangeType(overrideEntry.Value, property.PropertyType);
                                    }

                                    if (!Equals(oldValue, newValue))
                                    {
                                        property.SetValue(item, newValue);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine($"[Warcraft] Failed to override property '{overrideEntry.Key}' of item '{item.InternalName}': {ex.Message}");
                                }
                            }
                            else
                            {
                                Console.WriteLine($"[Warcraft] Failed to override property '{overrideEntry.Key}' of item '{item.InternalName}'");
                            }
                        }
                    }

                    if (item.Price < 0)
                    {
                        item.Price = 0;
                    }
                }
            }

            foreach (var disabledItem in items.Where(i => i?.IsDisabled == true))
            {
                Console.WriteLine($"[Warcraft] Disabling item: {disabledItem.InternalName}");
            }
        }

        internal static Dictionary<string, Dictionary<string, object>> GetConfigurableProperties(this List<ShopItem> items)
        {
            return items.Where(i => !string.IsNullOrEmpty(i.InternalName))
                .ToDictionary(
                    i => i.InternalName,
                    i => i.GetType()
                          .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                          .Where(p => p.CanRead && p.CanWrite && Attribute.IsDefined(p, typeof(Configurable)))
                          .ToDictionary(
                              p => p.Name,
                              p =>
                              {
                                  var value = p.GetValue(i);
                                  if (value == null)
                                      return p.PropertyType.IsValueType ? Activator.CreateInstance(p.PropertyType) : null;

                                  return value;
                              }
                          )
                );
        }
    }
}
