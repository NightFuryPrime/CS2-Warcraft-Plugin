using Microsoft.Extensions.Localization;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Frozen;
using System;
using CounterStrikeSharp.API.Modules.Utils;
using System.Text.RegularExpressions;
using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Tasks;

namespace WarcraftPlugin.lang
{
    public static partial class LocalizerMiddleware
    {
        internal static IStringLocalizer Load(IStringLocalizer localizer, string moduleDirectory)
        {
            var chatColors = GetChatColors();

            List<LocalizedString> customHeroLocalizerStrings = LoadCustomHeroLocalizations(moduleDirectory, chatColors);

            // Process the localizer strings
            var localizedStrings = localizer.GetAllStrings()
                .Select(ls => new LocalizedString(ls.Name, ReplaceChatColors(ls.Value, chatColors), ls.ResourceNotFound, ls.SearchedLocation))
                .Concat(customHeroLocalizerStrings)
                .ToList();

            return new WarcraftLocalizer(localizedStrings);
        }

        private static List<LocalizedString> LoadCustomHeroLocalizations(string moduleDirectory, IReadOnlyDictionary<string, string> chatColors)
        {
            var langDir = Path.Combine(moduleDirectory, "lang");
            if (!Directory.Exists(langDir))
                return [];

            var isoCode = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var searchPattern = $"*.{isoCode}*.json";
            var fallbackSearchPattern = "*.en*.json";

            var files = Directory.EnumerateFiles(langDir, searchPattern);
            if (!string.Equals(isoCode, "en", StringComparison.OrdinalIgnoreCase))
            {
                files = files.Concat(Directory.EnumerateFiles(langDir, fallbackSearchPattern));
            }

            var distinctFiles = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (distinctFiles.Length == 0)
                return [];

            var concurrentLocalizerStrings = new ConcurrentBag<LocalizedString>();
            var jsonOptions = new JsonSerializerOptions
            {
                AllowTrailingCommas = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            };

            Parallel.ForEach(distinctFiles, file =>
            {
                var jsonContent = File.ReadAllText(file);
                var customHeroLocalizations = JsonSerializer.Deserialize<Dictionary<string, string>>(jsonContent, jsonOptions);

                if (customHeroLocalizations != null)
                {
                    foreach (var localization in customHeroLocalizations)
                    {
                        concurrentLocalizerStrings.Add(
                            new LocalizedString(
                                localization.Key,
                                ReplaceChatColors(localization.Value, chatColors),
                                resourceNotFound: false,
                                searchedLocation: file));
                    }
                }
            });

            return concurrentLocalizerStrings
                .GroupBy(ls => ls.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.FirstOrDefault(ls => !(ls.SearchedLocation?.Contains(".en.", StringComparison.OrdinalIgnoreCase) ?? false)) ?? g.First())
                .ToList();
        }

        internal static FrozenDictionary<string, string> GetChatColors()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var field in typeof(ChatColors).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var val = field.GetValue(null);
                if (val != null)
                {
                    map[field.Name] = val.ToString() ?? string.Empty;
                }
            }

            foreach (var prop in typeof(ChatColors).GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (!map.ContainsKey(prop.Name))
                {
                    var val = prop.GetValue(null);
                    if (val != null)
                    {
                        map[prop.Name] = val.ToString() ?? string.Empty;
                    }
                }
            }

            return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        [GeneratedRegex(@"\{([A-Za-z_]+)\}", RegexOptions.CultureInvariant)]
        private static partial Regex ChatColorRegex();

        internal static string ReplaceChatColors(string input, IReadOnlyDictionary<string, string> chatColors)
        {
            if (string.IsNullOrEmpty(input))
                return input ?? string.Empty;

            return ChatColorRegex().Replace(input, match =>
            {
                var key = match.Groups[1].Value;
                return chatColors.TryGetValue(key, out var value) ? value : "UNKNOWN-COLOR";
            });
        }
    }

    public class WarcraftLocalizer : IStringLocalizer
    {
        private readonly LocalizedString[] _allStrings;
        private readonly FrozenDictionary<string, LocalizedString> _lookup;

        public WarcraftLocalizer(IEnumerable<LocalizedString> localizedStrings)
        {
            var map = new Dictionary<string, LocalizedString>(StringComparer.OrdinalIgnoreCase);
            if (localizedStrings != null)
            {
                foreach (var entry in localizedStrings)
                {
                    if (entry != null && !string.IsNullOrEmpty(entry.Name))
                    {
                        map[entry.Name] = entry;
                    }
                }
            }

            _lookup = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
            _allStrings = [.. _lookup.Values];
        }

        internal bool ContainsKey(string name) =>
            !string.IsNullOrEmpty(name) && _lookup.ContainsKey(name);

        public LocalizedString this[string name]
        {
            get
            {
                if (!string.IsNullOrEmpty(name) && _lookup.TryGetValue(name, out var found))
                    return found;

                var fallback = name?.ToLowerInvariant() ?? string.Empty;
                return new LocalizedString(fallback, fallback, resourceNotFound: true);
            }
        }

        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                var baseEntry = this[name];
                if (arguments == null || arguments.Length == 0)
                    return baseEntry;

                return new LocalizedString(
                    baseEntry.Name,
                    string.Format(baseEntry.Value, arguments),
                    baseEntry.ResourceNotFound,
                    baseEntry.SearchedLocation);
            }
        }

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => _allStrings;

        public IStringLocalizer WithCulture(CultureInfo culture) => this;
    }

    public static class StringLocalizerExtensions
    {
        public static bool Exists(this IStringLocalizer localizer, string name)
        {
            if (localizer == null || string.IsNullOrEmpty(name))
                return false;

            if (localizer is WarcraftLocalizer warcraftLocalizer)
                return warcraftLocalizer.ContainsKey(name);

            return localizer.GetAllStrings(includeParentCultures: true)
                .Any(ls => ls.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
