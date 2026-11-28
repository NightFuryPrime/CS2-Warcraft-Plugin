using System;
using System.Collections.Generic;
using WarcraftPlugin.Helpers;

namespace WarcraftPlugin.Events;

internal sealed class HurtOtherDeduper
{
    private readonly Dictionary<HurtOtherDedupeKey, float> _lastShotgunHitByKey = [];
    private readonly List<HurtOtherDedupeKey> _staleScratch = [];

    internal void Reset() => _lastShotgunHitByKey.Clear();

    internal bool ShouldProcess(nint attackerHandle, nint victimHandle, string weaponName, float currentTime)
    {
        if (!WeaponTypes.IsShotgun(weaponName))
            return true;

        var key = new HurtOtherDedupeKey(attackerHandle, victimHandle, WeaponTypes.NormalizeName(weaponName));
        if (_lastShotgunHitByKey.TryGetValue(key, out var lastTime))
        {
            if (lastTime == currentTime)
                return false;

            if (currentTime < lastTime)
            {
                _lastShotgunHitByKey.Clear();
            }
        }

        _lastShotgunHitByKey[key] = currentTime;
        Prune(currentTime);
        return true;
    }

    private void Prune(float currentTime)
    {
        if (_lastShotgunHitByKey.Count < 128)
            return;

        _staleScratch.Clear();
        foreach (var entry in _lastShotgunHitByKey)
        {
            if (currentTime < entry.Value || currentTime - entry.Value > 1f)
            {
                _staleScratch.Add(entry.Key);
            }
        }

        for (int i = 0; i < _staleScratch.Count; i++)
        {
            _lastShotgunHitByKey.Remove(_staleScratch[i]);
        }
        _staleScratch.Clear();
    }

    private readonly record struct HurtOtherDedupeKey(nint Attacker, nint Victim, string Weapon);
}
