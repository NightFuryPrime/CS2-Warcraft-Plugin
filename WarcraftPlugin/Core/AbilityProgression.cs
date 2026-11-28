using System;
using System.Collections.Generic;
using System.Linq;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;

namespace WarcraftPlugin.Core
{
    internal static class AbilityProgression
    {
        internal static int GetFreeSkillPoints(WarcraftPlayer wcPlayer)
        {
            if (wcPlayer == null) return 0;

            var wcClass = wcPlayer.GetClass();
            var abilityCount = Math.Min(wcClass?.Abilities?.Count ?? 4, 4);
            var totalPointsUsed = 0;
            for (int i = 0; i < abilityCount; i++)
            {
                totalPointsUsed += wcPlayer.GetAbilityLevel(i);
            }

            var clampedLevel = Math.Clamp(wcPlayer.GetLevel(), 0, WarcraftPlugin.MaxLevel);
            return Math.Max(0, clampedLevel - totalPointsUsed);
        }

        internal static int GetFreeSkillPoints(int level, IEnumerable<int> abilityLevels)
        {
            var clampedLevel = Math.Clamp(level, 0, WarcraftPlugin.MaxLevel);
            var totalPointsUsed = abilityLevels?.Sum() ?? 0;
            return Math.Max(0, clampedLevel - totalPointsUsed);
        }

        internal static void AutoSpendSkillPoints(WarcraftPlayer wcPlayer)
        {
            if (wcPlayer == null) return;
            var wcClass = wcPlayer.GetClass();
            var abilityCount = Math.Min(wcClass?.Abilities?.Count ?? 4, 4);
            if (abilityCount <= 0)
                return;

            Span<int> available = stackalloc int[4];
            while (GetFreeSkillPoints(wcPlayer) > 0)
            {
                int count = 0;
                for (int i = 0; i < abilityCount; i++)
                {
                    if (wcPlayer.GetAbilityLevel(i) < WarcraftPlayer.GetMaxAbilityLevel(i) &&
                        (i != WarcraftPlayer.UltimateAbilityIndex || wcPlayer.IsMaxLevel))
                    {
                        available[count++] = i;
                    }
                }

                if (count == 0)
                    break;

                var index = available[RandomProvider.Next(count)];
                if (!wcPlayer.GrantAbilityLevel(index))
                    break;
            }
        }
    }
}
