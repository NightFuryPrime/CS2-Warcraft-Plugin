using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Translations;
using CounterStrikeSharp.API.Modules.Utils;
using Tomlyn.Model;
using static CS2MenuManager.API.Class.ConfigManager;

namespace CS2MenuManager.API.Class;

internal static partial class Library
{
    [GeneratedRegex("<[^>]+>", RegexOptions.Compiled)] private static partial Regex TagRegex();

    private static readonly HashSet<string> VoidHtmlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };

    public static void SaveSpeed(this CCSPlayerController player, ref float oldModifier)
    {
        if (player?.IsValid == true && player.PlayerPawn?.IsValid == true && player.PlayerPawn.Value is { IsValid: true } playerPawn)
            oldModifier = playerPawn.VelocityModifier > 0f ? playerPawn.VelocityModifier : 1.0f;
    }

    public static void Freeze(this CCSPlayerController player)
    {
        if (player?.IsValid == true && player.PlayerPawn?.IsValid == true && player.PlayerPawn.Value is { IsValid: true } playerPawn)
        {
            playerPawn.VelocityModifier = 0.0f;
            WarcraftPlugin.Helpers.Warcraft.SafeSetStateChanged(playerPawn, "CCSPlayerPawn", "m_flVelocityModifier");
        }
    }

    public static void Unfreeze(this CCSPlayerController player, float oldModifier)
    {
        if (player?.IsValid != true || player.PlayerPawn?.IsValid != true || player.PlayerPawn.Value is not { IsValid: true } playerPawn)
            return;

        WarcraftPlugin.Core.DerivedPlayerStateManager.RestoreAfterExternalFreeze(player, playerPawn, oldModifier);
    }

    public static string Localizer(this CCSPlayerController player, string key, params object?[] args)
    {
        CultureInfo cultureInfo = player?.IsValid == true && !player.IsBot ? player.GetLanguage() : CultureInfo.InvariantCulture;

        if (Config.Lang.TryGetValue(cultureInfo.Name, out Dictionary<string, string>? lang) && lang.TryGetValue(key, out string? text))
            return FormatLocalized(text, args);

        string shortName = cultureInfo.TwoLetterISOLanguageName.ToLowerInvariant();
        return Config.Lang.TryGetValue(shortName, out lang) && lang.TryGetValue(key, out text)
            ? FormatLocalized(text, args)
            : Config.Lang.TryGetValue("en", out lang) && lang.TryGetValue(key, out text) ? FormatLocalized(text, args) : key;
    }

    private static string FormatLocalized(string text, object?[] args)
    {
        string colored = text.ReplaceColorTags();
        return args.Length == 0 ? colored : string.Format(colored, args);
    }

    public static string TruncateHtml(this string html, int maxLength)
    {
        if (maxLength <= 0 || string.IsNullOrEmpty(html))
            return html;

        string textOnly = TagRegex().Replace(html, string.Empty);
        if (textOnly.Length <= maxLength)
            return html;

        Stack<string> tagStack = new();
        StringBuilder result = new();
        int visibleLength = 0, i = 0;

        while (i < html.Length && visibleLength < maxLength)
        {
            if (html[i] == '<')
            {
                Match match = TagRegex().Match(html, i);
                if (match.Success && match.Index == i)
                {
                    string tag = match.Value;
                    result.Append(tag);
                    i += tag.Length;

                    if (!tag.StartsWith("</", StringComparison.Ordinal))
                    {
                        string tagName = tag.Split([' ', '>', '/'], StringSplitOptions.RemoveEmptyEntries)[0].TrimStart('<');
                        if (!tag.EndsWith("/>", StringComparison.Ordinal) && !tagName.StartsWith('!') && !VoidHtmlTags.Contains(tagName))
                            tagStack.Push(tagName);
                    }
                    else if (tagStack.Count > 0)
                    {
                        tagStack.Pop();
                    }

                    continue;
                }
            }

            result.Append(html[i]);
            visibleLength++;
            i++;
        }

        while (tagStack.Count > 0)
            result.Append($"</{tagStack.Pop()}>");

        return result.ToString();
    }

    public static char GetChatColor(this string colorName)
    {
        if (string.IsNullOrWhiteSpace(colorName))
            return ChatColors.Default;

        if (colorName.Length == 1 && colorName[0] <= '\x10')
            return colorName[0];

        var field = typeof(ChatColors).GetField(
            colorName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.IgnoreCase);
        return field?.GetValue(null) is char color ? color : ChatColors.Default;
    }

    public static T GetValueOrDefault<T>(this TomlTable table, string key, T defaultValue)
    {
        if (!table.TryGetValue(key, out object value))
            return defaultValue;

        try
        {
            return (T)Convert.ChangeType(value, typeof(T));
        }
        catch
        {
            return defaultValue;
        }
    }
}