using System.Drawing;
using WarcraftPlugin.Core;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Menu.WarcraftMenu
{
    internal static class SkillsMenu
    {
        internal static void Show(WarcraftPlayer wcPlayer, int? selectedOptionIndex = null)
        {
            if (wcPlayer?.Player == null || !wcPlayer.Player.IsValid)
                return;

            var plugin = WarcraftPlugin.Instance;
            var warcraftClass = wcPlayer.GetClass();
            if (plugin == null || warcraftClass == null)
                return;

            var builder = MenuBuilder.Create(@$"<font color='{warcraftClass.DefaultColor.AdjustBrightness(1.3f).ToHex()}' class='{FontSizes.FontSizeM}'>{warcraftClass.LocalizedDisplayName}</font><font color='gold' class='{FontSizes.FontSizeSm}'> - {plugin.Localizer["menu.skills.level"]} {wcPlayer.GetLevel()}</font><br>
                <font color='#90EE90' class='{FontSizes.FontSizeS}'>{plugin.Localizer["menu.skills.available", AbilityProgression.GetFreeSkillPoints(wcPlayer)]}</font>");

            for (int i = 0; i < warcraftClass.Abilities.Count; i++)
            {
                var ability = warcraftClass.GetAbility(i);
                var abilityLevel = wcPlayer.GetAbilityLevel(i);
                var maxAbilityLevel = WarcraftPlayer.GetMaxAbilityLevel(i);

                var isUltimate = i == WarcraftPlayer.UltimateAbilityIndex;
                var isDisabled = false;

                if (abilityLevel == maxAbilityLevel || AbilityProgression.GetFreeSkillPoints(wcPlayer) == 0)
                {
                    isDisabled = true;
                }

                var color = isDisabled ? Color.Gray : Color.White;

                var abilityLevelColor = abilityLevel > 0 ? "#90EE90" : "white";

                var abilityProgressString = (abilityLevel == maxAbilityLevel)
                    ? $"<font color='darkgrey'>({abilityLevel}/{maxAbilityLevel})</font>"
                    : $"<font color='darkgrey'>(</font>" +
                      $"<font color='{abilityLevelColor}'>{abilityLevel}</font>" +
                      $"<font color='darkgrey'>/{maxAbilityLevel})</font>";

                var displayString = $"<font color='{color.Name}' class='{FontSizes.FontSizeSm}'>{ability.DisplayName} {abilityProgressString}</font>";

                if (isUltimate && abilityLevel != maxAbilityLevel) //Ultimate ability
                {
                    if (wcPlayer.IsMaxLevel)
                    {
                        if (!isDisabled)
                        {
                            color = Color.MediumPurple;
                            displayString = $"<font color='{color.Name}' class='{FontSizes.FontSizeSm}'>{ability.DisplayName} {abilityProgressString}</font>";
                        }
                    }
                    else
                    {
                        isDisabled = true;
                        color = Color.Gray;
                        displayString = $"<font color='{color.Name}' class='{FontSizes.FontSizeSm}'>{ability.DisplayName} ({plugin.Localizer["menu.skills.ultimate.level", WarcraftPlugin.MaxLevel]})</font>";
                    }
                }

                var subDisplayString = $"<font color='#D3D3D3' class='{FontSizes.FontSizeS}'>{ability.Description}</font>";

                var abilityIndex = i;
                builder.AddOption(displayString, subDisplayString, (p, opt) =>
                {
                    if (p == null || !p.IsValid)
                        return;

                    var livePlayer = p.GetWarcraftPlayer();
                    if (livePlayer == null)
                        return;

                    if (!isDisabled && livePlayer.GrantAbilityLevel(abilityIndex))
                    {
                        plugin.MarkPlayerProgressDirty(p, "skill-menu");
                    }
                    else
                    {
                        p.PlayLocalSound("sounds/ui/menu_invalid.vsnd");
                    }

                    Show(livePlayer, opt.Index);
                });
            }

            MenuManager.OpenMainMenu(wcPlayer.Player, builder.Build(), selectedOptionIndex);
        }
    }
}
