using CounterStrikeSharp.API.Core;
using System;
using System.Collections.Generic;
using WarcraftPlugin.Core;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;

namespace WarcraftPlugin.Models
{
    public class WarcraftPlayer
    {
        internal int Index => Player?.IsValid == true ? Player.Slot : Math.Max(0, CapturedSlot);
        internal int CapturedSlot { get; }
        internal IntPtr CapturedHandle { get; }
        internal ulong CapturedSteamId { get; }
        internal string CapturedName { get; set; } = string.Empty;
        internal bool IsMaxLevel => currentLevel >= WarcraftPlugin.MaxLevel;
        internal CCSPlayerController GetPlayer() => Player;

        internal CCSPlayerController Player { get; init; }

        internal string DesiredClass { get; set; }
        internal bool DesiredClassReadyForNextSpawn { get; private set; }

        internal int currentXp;
        internal int currentLevel;
        internal int amountToLevel;
        internal string className;

        internal const int UltimateAbilityIndex = 3;

        private readonly List<int> _abilityLevels = [.. new int[4]];
        internal List<float> AbilityCooldowns = [.. new float[4]];

        internal readonly List<ShopItem> Items = [];

        private WarcraftClass _class;

        internal WarcraftPlayer(CCSPlayerController player)
        {
            Player = player;
            if (player != null && player.IsValid)
            {
                CapturedSlot = player.Slot;
                CapturedHandle = player.Handle;
                CapturedSteamId = player.SteamID;
                CapturedName = player.GetRealPlayerName();
            }
            else
            {
                CapturedSlot = -1;
                CapturedHandle = IntPtr.Zero;
                CapturedSteamId = 0;
                CapturedName = string.Empty;
            }
        }

        internal void LoadClassInformation(ClassInformation dbRace, XpSystem xpSystem)
        {
            currentLevel = Math.Clamp(dbRace.CurrentLevel, 0, WarcraftPlugin.MaxLevel);
            currentXp = Math.Max(0, dbRace.CurrentXp);
            className = dbRace.RaceName;
            amountToLevel = currentLevel >= WarcraftPlugin.MaxLevel ? 0 : xpSystem.GetXpForLevel(currentLevel);

            _abilityLevels[0] = Math.Clamp(dbRace.Ability1Level, 0, GetMaxAbilityLevel(0));
            _abilityLevels[1] = Math.Clamp(dbRace.Ability2Level, 0, GetMaxAbilityLevel(1));
            _abilityLevels[2] = Math.Clamp(dbRace.Ability3Level, 0, GetMaxAbilityLevel(2));
            _abilityLevels[3] = Math.Clamp(dbRace.Ability4Level, 0, GetMaxAbilityLevel(3));

            _class = WarcraftPlugin.Instance.classManager.InstantiateClassByName(className);
            _class.WarcraftPlayer = this;
            _class.Player = Player;
        }

        public int GetLevel()
        {
            if (currentLevel > WarcraftPlugin.MaxLevel) return WarcraftPlugin.MaxLevel;

            return currentLevel;
        }

        public override string ToString()
        {
            return
                $"[{Index}]: {{raceName={className}, currentLevel={currentLevel}, currentXp={currentXp}, amountToLevel={amountToLevel}}}";
        }

        public int GetAbilityLevel(int abilityIndex)
        {
            if (abilityIndex < 0 || abilityIndex >= _abilityLevels.Count)
                return 0;
            return _abilityLevels[abilityIndex];
        }

        public static int GetMaxAbilityLevel(int abilityIndex)
        {
            return abilityIndex == UltimateAbilityIndex ? WarcraftPlugin.MaxUltimateLevel : WarcraftPlugin.MaxSkillLevel;
        }

        public void SetAbilityLevel(int abilityIndex, int value)
        {
            if (abilityIndex < 0 || abilityIndex >= _abilityLevels.Count)
                return;

            _abilityLevels[abilityIndex] = Math.Clamp(value, 0, GetMaxAbilityLevel(abilityIndex));
        }

        public WarcraftClass GetClass()
        {
            return _class;
        }

        internal void QueueClassChange(string classInternalName)
        {
            DesiredClass = classInternalName;
            DesiredClassReadyForNextSpawn = false;
        }

        internal void MarkQueuedClassChangeReady()
        {
            if (!string.IsNullOrWhiteSpace(DesiredClass))
                DesiredClassReadyForNextSpawn = true;
        }

        internal void ClearQueuedClassChange()
        {
            DesiredClass = null;
            DesiredClassReadyForNextSpawn = false;
        }

        internal bool ShouldApplyQueuedClassChange(string currentClassName)
        {
            return DesiredClassReadyForNextSpawn &&
                   !string.IsNullOrWhiteSpace(DesiredClass) &&
                   !DesiredClass.Equals(currentClassName, StringComparison.OrdinalIgnoreCase);
        }

        public bool GrantAbilityLevel(int abilityIndex)
        {
            if (abilityIndex < 0 || abilityIndex >= _abilityLevels.Count)
                return false;

            var wcClass = GetClass();
            if (wcClass != null && abilityIndex >= wcClass.Abilities.Count)
                return false;

            if (AbilityProgression.GetFreeSkillPoints(this) <= 0)
                return false;

            var maxAbilityLevel = GetMaxAbilityLevel(abilityIndex);
            if (_abilityLevels[abilityIndex] >= maxAbilityLevel)
                return false;

            if (abilityIndex == UltimateAbilityIndex && !IsMaxLevel)
                return false;

            if (Player != null && Player.IsValid && !Player.IsBot)
            {
                Player.PlayLocalSound("sounds/buttons/button9.vsnd");
            }

            _abilityLevels[abilityIndex] += 1;
            return true;
        }
    }
}
