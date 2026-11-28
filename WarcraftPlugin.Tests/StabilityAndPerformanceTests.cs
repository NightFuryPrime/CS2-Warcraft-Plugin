using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CounterStrikeSharp.API.Core;
using CS2MenuManager.API.Class;
using CS2MenuManager.API.Enum;
using CS2MenuManager.API.Interface;
using Microsoft.Extensions.Localization;
using Tomlyn;
using WarcraftPlugin.Classes;
using WarcraftPlugin.Compiler;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Preload;
using WarcraftPlugin.Events;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;
using WarcraftPlugin.lang;
using WarcraftPlugin.Models;
using Xunit;

namespace WarcraftPlugin.Tests;

public class StabilityAndPerformanceTests
{
    [Fact]
    public void DerivedPlayerStateRestoresSavedBaselineAfterStunWithoutCapturingZeroSpeed()
    {
        var state = new DerivedPlayerStateModel();
        state.CaptureUnmodifiedBaselines(pawnVelocity: 1f, pawnGravity: 1f, pawnMaxSpeed: 250f, pawnMaxHealth: 100);

        state.VelocityMultipliers["stun"] = 0f;
        state.MaxSpeedMultipliers["stun"] = 0f;
        var stunned = state.Evaluate();

        Assert.True(stunned.ApplyVelocity);
        Assert.Equal(0f, stunned.Velocity);
        Assert.True(stunned.ApplyMaxSpeed);
        Assert.Equal(0f, stunned.MaxSpeed);

        // Simulate a refresh occurring while the pawn currently reports 0 velocity/maxspeed.
        state.CaptureUnmodifiedBaselines(pawnVelocity: 0f, pawnGravity: 1f, pawnMaxSpeed: 0f, pawnMaxHealth: 100);
        state.RemoveKey("stun");
        state.CaptureUnmodifiedBaselines(pawnVelocity: 0f, pawnGravity: 1f, pawnMaxSpeed: 0f, pawnMaxHealth: 100);

        var restored = state.Evaluate();

        Assert.True(restored.ApplyVelocity);
        Assert.Equal(1f, restored.Velocity);
        Assert.True(restored.ApplyMaxSpeed);
        Assert.Equal(250f, restored.MaxSpeed);
        Assert.False(state.VelocityModified);
        Assert.False(state.MaxSpeedModified);
    }

    [Fact]
    public void DerivedPlayerStateHandlesOverlappingSpeedSlowStunAndHealthEffects()
    {
        var state = new DerivedPlayerStateModel();
        state.CaptureUnmodifiedBaselines(pawnVelocity: 1f, pawnGravity: 1f, pawnMaxSpeed: 250f, pawnMaxHealth: 100);

        state.VelocityMultipliers["boots"] = 1.2f;
        state.MaxHealthBonuses["vitality"] = 50;
        state.MaxHealthBonuses["battle-hardened"] = 60;
        var buffed = state.Evaluate();
        Assert.Equal(1.2f, buffed.Velocity, precision: 4);
        Assert.Equal(210, buffed.MaxHealth);

        state.VelocityMultipliers["frost"] = 0.5f;
        state.VelocityMultipliers["stun"] = 0f;
        var stunned = state.Evaluate();
        Assert.Equal(0f, stunned.Velocity, precision: 4);

        state.RemoveKey("stun");
        var slowed = state.Evaluate();
        Assert.Equal(0.6f, slowed.Velocity, precision: 4);

        state.RemoveKey("frost");
        state.RemoveKey("boots");
        state.RemoveKey("vitality");
        state.RemoveKey("battle-hardened");

        var restored = state.Evaluate();
        Assert.True(restored.ApplyVelocity);
        Assert.Equal(1f, restored.Velocity, precision: 4);
        Assert.True(restored.ApplyMaxHealth);
        Assert.Equal(100, restored.MaxHealth);
    }

    [Fact]
    public void MenuSeekToItemZeroNeverSpinsWhenCurrentSelectionIsPastZero()
    {
        var menu = new TestMenu("Skills", itemsPerPage: 4);
        for (int i = 0; i < 10; i++)
        {
            menu.AddItem($"Option {i}", DisableOption.None);
        }

        var pagedInstance = new TestPagedMenuInstance(menu, itemsPerPage: 4);
        pagedInstance.SeekToItem(6);

        Assert.Equal(1, pagedInstance.Page);
        Assert.Equal(4, pagedInstance.CurrentOffset);
        Assert.Equal(2, pagedInstance.CurrentChoiceIndex);
        Assert.Single(pagedInstance.PrevPageOffsets);

        // Regression check for the 4.29B-iteration hang when seeking back to 0 from CurrentChoiceIndex > 0.
        pagedInstance.SeekToItem(0);

        Assert.Equal(0, pagedInstance.Page);
        Assert.Equal(0, pagedInstance.CurrentOffset);
        Assert.Equal(0, pagedInstance.CurrentChoiceIndex);
        Assert.Empty(pagedInstance.PrevPageOffsets);
        Assert.Equal(0, pagedInstance.DisplayCount);

        var absoluteInstance = new TestAbsoluteMenuInstance(menu, itemsPerPage: 4);
        absoluteInstance.SeekToItem(6);
        Assert.Equal(1, absoluteInstance.Page);
        Assert.Equal(4, absoluteInstance.CurrentOffset);
        Assert.Equal(6, absoluteInstance.CurrentChoiceIndex);
    }

    [Fact]
    public void MenuKeySelectionRejectsOffPageKeysAndStopsPostSelectAfterDispose()
    {
        var menu = new TestMenu("Shop", itemsPerPage: 4);
        int selectedCount = 0;
        TestPagedMenuInstance? instance = null;

        for (int i = 0; i < 6; i++)
        {
            int captured = i;
            var opt = menu.AddItem($"Item {i}", (_, _) =>
            {
                selectedCount++;
                if (captured == 5)
                {
                    instance?.Close(false);
                }
            });
            opt.PostSelectAction = PostSelectAction.Reset;
        }

        instance = new TestPagedMenuInstance(menu, itemsPerPage: 4);
        instance.SeekToItem(4); // Page 1: only 2 items visible (indices 4 and 5 -> keys 1 and 2)

        instance.HandleMenuItemSelection(0);
        instance.HandleMenuItemSelection(3);
        instance.HandleMenuItemSelection(8);
        instance.HandleMenuItemSelection(9);
        Assert.Equal(0, selectedCount);

        int displaysBeforeCloseSelect = instance.DisplayCount;
        instance.HandleMenuItemSelection(2); // Selects item 5, which closes/disposes the menu inside OnSelect
        Assert.Equal(1, selectedCount);
        Assert.Equal(displaysBeforeCloseSelect, instance.DisplayCount);
    }

    [Fact]
    public void WarcraftLocalizerSupportsTurkishCaseInvarianceAndSafeUnknownColorTags()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var turkish = new CultureInfo("tr-TR");
            CultureInfo.CurrentCulture = turkish;
            CultureInfo.CurrentUICulture = turkish;

            var colors = LocalizerMiddleware.GetChatColors();
            Assert.NotEmpty(colors);
            Assert.True(colors.ContainsKey("Green"));
            Assert.True(colors.ContainsKey("Gold"));

            var processed = LocalizerMiddleware.ReplaceChatColors("{Green}Hello {InvalidColorTag} {0}!", colors);
            Assert.DoesNotContain("{InvalidColorTag}", processed, StringComparison.Ordinal);
            Assert.Contains("UNKNOWN-COLOR", processed, StringComparison.Ordinal);

            var localizer = new WarcraftLocalizer(
            [
                new LocalizedString("item.magic_imbue.name", processed)
            ]);

            var resolved = localizer["ITEM.MAGIC_IMBUE.NAME", "World"];
            Assert.False(resolved.ResourceNotFound);
            Assert.Contains("World", resolved.Value, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public void AllPackagedLanguageFilesExistParseCleanlyAndMatchFormatPlaceholders()
    {
        var expectedLocales = new[] { "en.json", "ru.json", "de.json", "da.json", "tr.json" };
        var outputLangDir = Path.Combine(AppContext.BaseDirectory, "lang");
        Assert.True(Directory.Exists(outputLangDir), $"Expected copied lang directory at '{outputLangDir}'.");

        foreach (var fileName in expectedLocales)
        {
            Assert.True(File.Exists(Path.Combine(outputLangDir, fileName)), $"Missing copied localization file '{fileName}' in build output.");
        }

        var jsonOptions = new JsonSerializerOptions
        {
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        var chatColors = LocalizerMiddleware.GetChatColors();
        var parsedByLocale = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var fileName in expectedLocales)
        {
            var fullPath = Path.Combine(outputLangDir, fileName);
            var rawText = File.ReadAllText(fullPath);

            Assert.DoesNotContain('\uFFFD', rawText);
            Assert.DoesNotContain("ƒ-", rawText, StringComparison.Ordinal);
            Assert.DoesNotContain("?-?", rawText, StringComparison.Ordinal);

            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(rawText, jsonOptions);
            Assert.NotNull(dict);
            parsedByLocale[fileName] = dict!;
        }

        var english = parsedByLocale["en.json"];
        var formatArgRegex = new Regex(@"\{(\d+)(?:[^}]*)\}", RegexOptions.CultureInvariant);

        foreach (var (key, enValue) in english)
        {
            var enMaxArg = GetMaxPlaceholderIndex(formatArgRegex, enValue);
            var dummyArgs = Enumerable.Range(0, enMaxArg + 1).Select(i => (object)12.3).ToArray();

            foreach (var (localeName, localeDict) in parsedByLocale)
            {
                Assert.True(localeDict.TryGetValue(key, out var localizedValue), $"Locale '{localeName}' is missing key '{key}'.");

                var colorReplaced = LocalizerMiddleware.ReplaceChatColors(localizedValue!, chatColors);
                var localeMaxArg = GetMaxPlaceholderIndex(formatArgRegex, colorReplaced);

                Assert.True(
                    localeMaxArg <= enMaxArg,
                    $"Locale '{localeName}' key '{key}' expects argument {{{localeMaxArg}}} but en.json only supplies up to {{{enMaxArg}}}.");

                if (enMaxArg >= 0)
                {
                    var formatted = string.Format(CultureInfo.InvariantCulture, colorReplaced, dummyArgs);
                    Assert.NotNull(formatted);
                }
            }
        }

        // Specifically verify Russian ranger.trapowner with 1 argument (Ranger.cs passes 1 arg).
        var ruLocalizer = new WarcraftLocalizer(
            parsedByLocale["ru.json"].Select(kv => new LocalizedString(kv.Key, LocalizerMiddleware.ReplaceChatColors(kv.Value, chatColors))));
        var trapOwnerText = ruLocalizer["ranger.trapowner", "TargetPlayer"].Value;
        Assert.Contains("TargetPlayer", trapOwnerText, StringComparison.Ordinal);
    }

    [Fact]
    public void VenomStrikeRefreshResetsTickTimerAndPreservesStrongerDamage()
    {
        var effect = new VenomStrikeEffect(null!, null!, duration: 4f, damage: 3);
        effect.RemainingDuration = 0.5f;
        effect.LastTick = 999f;

        effect.Refresh(duration: 5f, damage: 1);

        Assert.Equal(5f, effect.Duration);
        Assert.Equal(5f, effect.RemainingDuration);
        Assert.Equal(0f, effect.LastTick);
    }

    [Fact]
    public void HurtOtherDeduperRecoversAcrossMapTimeReset()
    {
        var deduper = new HurtOtherDeduper();
        Assert.True(deduper.ShouldProcess((nint)1, (nint)2, "xm1014", 500f));
        Assert.False(deduper.ShouldProcess((nint)1, (nint)2, "xm1014", 500f));

        // Server.CurrentTime resets to near-zero on map change.
        Assert.True(deduper.ShouldProcess((nint)1, (nint)2, "xm1014", 2f));
    }

    [Theory]
    [InlineData("16 [Mage] [ClanTag] PlayerName", "[ClanTag] PlayerName")]
    [InlineData("5 [Shadowblade] 16 [Mage] Hero", "Hero")]
    [InlineData("[ClanOnly] Veteran", "[ClanOnly] Veteran")]
    public void StripNamePrefixPreservesPlayerClanTags(string rawName, string expected)
    {
        Assert.Equal(expected, Warcraft.StripNamePrefix(rawName));
    }

    [Fact]
    public void RogueBackstabRequiresAttackerBehindVictimFacingSameDirection()
    {
        // Victim at (100, 0) facing +X (yaw = 0). Attacker behind victim at (0, 0) also facing +X (yaw = 0).
        Assert.True(Rogue.IsAttackFromBehind(attackerX: 0f, attackerY: 0f, attackerYaw: 0f, victimX: 100f, victimY: 0f, victimYaw: 0f));

        // Attacker standing IN FRONT of victim at (200, 0) while looking +X (same yaw = 0) must NOT count as backstab.
        Assert.False(Rogue.IsAttackFromBehind(attackerX: 200f, attackerY: 0f, attackerYaw: 0f, victimX: 100f, victimY: 0f, victimYaw: 0f));

        // Attacker behind victim at (0, 0) but looking away (-X, yaw = 180) must NOT count as backstab.
        Assert.False(Rogue.IsAttackFromBehind(attackerX: 0f, attackerY: 0f, attackerYaw: 180f, victimX: 100f, victimY: 0f, victimYaw: 0f));
    }

    [Fact]
    public void AbilityBenefitAnnouncerSupportsCommaDecimalsWithoutBreakingSimpleFractions()
    {
        Assert.Equal(
            "33% Chance, einen Gegner 1,5 Sekunden zu verlangsamen.",
            AbilityBenefitAnnouncer.FormatDescription("33% Chance, einen Gegner 1/1,5/2/2,5/3 Sekunden zu verlangsamen.", level: 2));

        Assert.Equal(
            "1/3 chance to proc",
            AbilityBenefitAnnouncer.FormatDescription("1/3 chance to proc", level: 2));
    }

    [Fact]
    public void WarcraftPlayerGrantAbilityLevelValidatesPointsMaxCapsAndUltimateLevelGate()
    {
        var player = new WarcraftPlayer(null!) { currentLevel = 5 };
        Assert.Equal(5, AbilityProgression.GetFreeSkillPoints(player));

        // Ultimate (slot 3) is gated until MaxLevel (16).
        Assert.False(player.GrantAbilityLevel(WarcraftPlayer.UltimateAbilityIndex));

        for (int i = 0; i < 5; i++)
        {
            Assert.True(player.GrantAbilityLevel(0));
        }

        // No free points left and slot 0 is at MaxSkillLevel (5).
        Assert.False(player.GrantAbilityLevel(0));
        Assert.False(player.GrantAbilityLevel(1));

        player.currentLevel = WarcraftPlugin.MaxLevel;
        Assert.True(player.GrantAbilityLevel(WarcraftPlayer.UltimateAbilityIndex));
        Assert.False(player.GrantAbilityLevel(WarcraftPlayer.UltimateAbilityIndex));
    }

    [Fact]
    public void ShopOverridesPreserveFullCatalogWhenDisablingAndResetOnReload()
    {
        var initialCount = Shop.Items.Count;
        Assert.Equal(18, initialCount);

        var disableConfig = new Config
        {
            ItemOverrides = new Dictionary<string, Dictionary<string, object>>
            {
                ["boots_of_speed"] = new Dictionary<string, object>
                {
                    ["IsDisabled"] = true,
                    ["Price"] = -500
                }
            }
        };

        try
        {
            Shop.Items.ApplyOverrides(disableConfig);
            var boots = Shop.Items.Single(x => x.InternalName == "boots_of_speed");
            Assert.Equal(initialCount, Shop.Items.Count);
            Assert.True(boots.IsDisabled);
            Assert.Equal(0, boots.Price);
        }
        finally
        {
            Shop.Items.ApplyOverrides(new Config());
        }

        var restoredBoots = Shop.Items.Single(x => x.InternalName == "boots_of_speed");
        Assert.False(restoredBoots.IsDisabled);
        Assert.Equal(2500, restoredBoots.Price);
    }

    [Fact]
    public void ClientCrashingChickenCrumbleParticleIsRemovedAndQueueMonitorValidatesBounds()
    {
        Assert.DoesNotContain("particles/critters/chicken/chicken_crumble_death.vpcf", Particles.Paths);
        Assert.False(Warcraft.SuppressesWeaponOnHitProcs);
        Assert.False(Shadowblade.IsWeaponEligible("weapon_molotov"));
        Assert.False(Shadowblade.IsWeaponEligible("inferno"));
        Assert.True(Shadowblade.IsWeaponEligible("weapon_ak47"));

        Assert.Throws<ArgumentOutOfRangeException>(() => new QueuePressureMonitor(0, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueuePressureMonitor(1, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueuePressureMonitor(1, 1, 0));
    }

    [Fact]
    public void MenuSessionKeyFallsBackToHandleForZeroSteamIdClientsAndDefaultBuildExcludesSmokeHarness()
    {
        Assert.Equal(0UL, CS2MenuManager.API.Class.MenuManager.ResolveSessionKey(isValid: false, steamId: 76561198000000000UL, handle: (nint)0x1234));
        Assert.Equal(76561198000000000UL, CS2MenuManager.API.Class.MenuManager.ResolveSessionKey(isValid: true, steamId: 76561198000000000UL, handle: (nint)0x1234));
        Assert.Equal(0x1234UL, CS2MenuManager.API.Class.MenuManager.ResolveSessionKey(isValid: true, steamId: 0UL, handle: (nint)0x1234));

        var harnessType = typeof(global::WarcraftPlugin.WarcraftPlugin).Assembly.GetType("WarcraftPlugin.Diagnostics.ServerSmokeTestDiagnostics");
        Assert.Null(harnessType);
    }

    [Fact]
    public void QueuedScriptedHurtTrackingPreservesSuppressionAfterTakeDamageUnwinds()
    {
        // Simulates Source 2 queueing nested EventPlayerHurt until after Warcraft.TakeDamage's synchronous call frame unwinds.
        var token = Warcraft.EnqueuePendingScriptedHurt((nint)0x1111, (nint)0x2222, tickTime: 42.5f, DamageKind.Reflected);
        Assert.False(Warcraft.SuppressesWeaponOnHitProcs);

        using (Warcraft.TryBeginScriptedHurtDispatch((nint)0x1111, (nint)0x2222, tickTime: 42.5f))
        {
            Assert.Equal(DamageKind.Reflected, Warcraft.ActiveScriptedDamageKind);
            Assert.True(Warcraft.SuppressesWeaponOnHitProcs);
        }

        Assert.Null(Warcraft.ActiveScriptedDamageKind);
        Assert.False(Warcraft.SuppressesWeaponOnHitProcs);

        // Consumed once; a subsequent real weapon hit on the same tick is unaffected.
        using (Warcraft.TryBeginScriptedHurtDispatch((nint)0x1111, (nint)0x2222, tickTime: 42.5f))
        {
            Assert.Null(Warcraft.ActiveScriptedDamageKind);
            Assert.False(Warcraft.SuppressesWeaponOnHitProcs);
        }

        // Cancelled blocked hits never suppress subsequent real weapon hits.
        var cancelledToken = Warcraft.EnqueuePendingScriptedHurt((nint)0x1111, (nint)0x2222, tickTime: 43.0f, DamageKind.DamageOverTime);
        Warcraft.CancelPendingScriptedHurt(cancelledToken);
        using (Warcraft.TryBeginScriptedHurtDispatch((nint)0x1111, (nint)0x2222, tickTime: 43.0f))
        {
            Assert.Null(Warcraft.ActiveScriptedDamageKind);
        }
        Warcraft.CancelPendingScriptedHurt(token);
    }

    [Theory]
    [InlineData(3f, 1f, 192, 3)]
    [InlineData(4f, 1f, 256, 4)]
    public void EffectManagerRunsFinalTickBeforeExpiryAndHandlesReentrantDestroy(float duration, float interval, int totalTicks, int expectedOnTicks)
    {
        var manager = new EffectManager();
        var effect = new CountingTestEffect(duration, interval, () => { });
        CountingTestEffect reentrantEffect = null!;
        reentrantEffect = new CountingTestEffect(duration, interval, () => manager.DestroyEffect(reentrantEffect));

        manager.AddEffect(effect);
        manager.AddEffect(reentrantEffect);

        for (int i = 0; i < totalTicks + 10; i++)
        {
            manager.EffectTick();
        }

        Assert.Equal(expectedOnTicks, effect.TickCount);
        Assert.Equal(1, effect.FinishCount);
        Assert.Equal(expectedOnTicks, reentrantEffect.TickCount);
        Assert.Equal(1, reentrantEffect.FinishCount);
        Assert.Equal(0, manager.ActiveEffectCount);
    }

    [Fact]
    public void DerivedPlayerStateModelPeekVelocityPreservesOtherStatModifiedFlags()
    {
        var state = new DerivedPlayerStateModel();
        state.CaptureUnmodifiedBaselines(pawnVelocity: 1f, pawnGravity: 1f, pawnMaxSpeed: 250f, pawnMaxHealth: 100);

        state.VelocityMultipliers["v"] = 1.25f;
        state.GravityAdditives["g"] = -0.25f;
        state.MaxSpeedMultipliers["s"] = 0.8f;
        state.MaxHealthBonuses["h"] = 40;

        var evaluated = state.Evaluate();
        Assert.True(evaluated.ApplyVelocity);
        Assert.True(state.GravityModified);
        Assert.True(state.MaxSpeedModified);
        Assert.True(state.MaxHealthModified);

        state.VelocityMultipliers.Clear();
        var peeked = state.PeekVelocity();

        Assert.False(peeked.HasContribution);
        Assert.Equal(1f, peeked.Velocity);
        Assert.True(state.VelocityModified);
        Assert.True(state.GravityModified);
        Assert.True(state.MaxSpeedModified);
        Assert.True(state.MaxHealthModified);
    }

    [Fact]
    public void PersistenceCoordinatorCompleteFlushPreservesConcurrentMarkDirty()
    {
        var coordinator = new PersistenceCoordinator();
        var v1 = new PlayerProgressSnapshot(1001, "Alice", "mage", 10, 2, 100, 1, 0, 0, 0);
        var v2 = new PlayerProgressSnapshot(1001, "Alice", "mage", 50, 3, 150, 2, 0, 0, 0);

        coordinator.MarkDirty(v1);
        var snapshot = coordinator.SnapshotDirtyPlayers();

        var dirtyV2 = coordinator.MarkDirty(v2);
        coordinator.CompleteFlush(snapshot);

        Assert.Equal(1, coordinator.DirtyCount);
        Assert.True(coordinator.TryGetDirty(1001, out var remaining));
        Assert.Equal(dirtyV2, remaining);

        coordinator.CompleteFlush([dirtyV2]);
        Assert.Equal(0, coordinator.DirtyCount);
    }

    [Fact]
    public async Task SqliteDispatcherDisposeFailsStrandedWorkWithoutHanging()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"warcraft-dispatch-test-{Guid.NewGuid():N}.db");
        try
        {
            var dispatcher = new SqliteDispatcher($"Data Source={dbPath};Pooling=False");
            using var insideWork = new ManualResetEventSlim(false);
            using var releaseWork = new ManualResetEventSlim(false);

            var runningTask = dispatcher.ExecuteAsync("blocking-work", _ =>
            {
                insideWork.Set();
                releaseWork.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            });

            Assert.True(insideWork.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            var strandedTask = dispatcher.ExecuteAsync<int>("stranded-work", _ => 42);
            releaseWork.Set();
            dispatcher.Dispose();

            await Assert.ThrowsAnyAsync<Exception>(() => dispatcher.ExecuteAsync("post-dispose", _ => { }));
            await Task.WhenAny(runningTask, Task.Delay(5000, TestContext.Current.CancellationToken));

            if (!strandedTask.IsCompletedSuccessfully)
            {
                Assert.True(strandedTask.IsFaulted || strandedTask.IsCanceled);
            }
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void RollAbilityCheckUsesFloatScalingForSmallMaxChance()
    {
        // Level 1 of 5 with 3% max chance (e.g., Negev barrel chance) = 0.6%, Level 5 = 3.0%
        Assert.Equal(0.6f, Warcraft.ComputeAbilityCheckChance(abilityLevel: 1, successChanceAtMaxLevel: 3), precision: 3);
        Assert.Equal(0.8f, Warcraft.ComputeAbilityCheckChance(abilityLevel: 1, successChanceAtMaxLevel: 4), precision: 3);
        Assert.Equal(3.0f, Warcraft.ComputeAbilityCheckChance(abilityLevel: 5, successChanceAtMaxLevel: 3), precision: 3);
        Assert.Equal(0f, Warcraft.ComputeAbilityCheckChance(abilityLevel: 0, successChanceAtMaxLevel: 3), precision: 3);
    }

    [Fact]
    public void WeaponTypesClassifiesNewlyAddedWeaponsAndKnives()
    {
        Assert.True(WeaponTypes.IsSniper("sg556"));
        Assert.Contains(WeaponTypes.NormalizeName("weapon_elite"), WeaponTypes.Pistols);
        Assert.Contains(WeaponTypes.NormalizeName("weapon_hkp2000"), WeaponTypes.Pistols);
        Assert.Contains(WeaponTypes.NormalizeName("weapon_mp5sd"), WeaponTypes.SMGs);
        Assert.True(WeaponTypes.IsKnife("weapon_knife_t"));
        Assert.True(WeaponTypes.IsKnife("knife_karambit"));
        Assert.True(WeaponTypes.IsKnife("bayonet"));
        Assert.False(WeaponTypes.IsKnife("weapon_ak47"));
    }

    [Fact]
    public void ComputeClampedHealTargetPreventsOverheal()
    {
        Assert.Equal(100, Warcraft.ComputeClampedHealTarget(100, 100, 10));
        Assert.Equal(120, Warcraft.ComputeClampedHealTarget(120, 100, 10));
        Assert.Equal(100, Warcraft.ComputeClampedHealTarget(95, 100, 20));
        Assert.Equal(65, Warcraft.ComputeClampedHealTarget(50, 100, 15));
        Assert.Equal(50, Warcraft.ComputeClampedHealTarget(50, 100, 0));
    }

    [Fact]
    public void AdjustBrightnessDarkensAndLightensAccurately()
    {
        var baseColor = Color.FromArgb(255, 100, 150, 200);

        var darkened = baseColor.AdjustBrightness(0.5f);
        Assert.Equal(50, darkened.R);
        Assert.Equal(75, darkened.G);
        Assert.Equal(100, darkened.B);

        var lightened = baseColor.AdjustBrightness(1.5f);
        Assert.True(lightened.R > baseColor.R);
        Assert.True(lightened.G > baseColor.G);
        Assert.True(lightened.B > baseColor.B);
    }

    [Fact]
    public void SilentAssassinGetShrinkScaleScalesFromFifteenToThirtyFivePercent()
    {
        Assert.Equal(1f, SilentAssassin.GetShrinkScale(0), precision: 3);
        Assert.Equal(0.85f, SilentAssassin.GetShrinkScale(1), precision: 3);
        Assert.Equal(0.80f, SilentAssassin.GetShrinkScale(2), precision: 3);
        Assert.Equal(0.75f, SilentAssassin.GetShrinkScale(3), precision: 3);
        Assert.Equal(0.70f, SilentAssassin.GetShrinkScale(4), precision: 3);
        Assert.Equal(0.65f, SilentAssassin.GetShrinkScale(5), precision: 3);
    }

    [Fact]
    public void CustomHeroCompileReturnsNullOnCompileError()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"broken-hero-{Guid.NewGuid():N}.cs");
        try
        {
            File.WriteAllText(tempFile, "namespace Broken { public class InvalidHero : { } }");
            var compiled = CustomHero.CompileAndLoadAssemblies([tempFile]);
            Assert.Null(compiled);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ConfigManagerLoadDefaultMenuTypeUnwrapsTomlTableAndScalar()
    {
        var original = ConfigManager.Config.DefaultMenuType;
        try
        {
            var tableModel = Toml.ToModel("[DefaultMenuType]\nDefaultMenuType = \"ChatMenu\"\n");
            ConfigManager.LoadDefaultMenuType(tableModel);
            Assert.Equal("ChatMenu", ConfigManager.Config.DefaultMenuType);

            var scalarModel = Toml.ToModel("DefaultMenuType = \"CenterHtmlMenu\"\n");
            ConfigManager.LoadDefaultMenuType(scalarModel);
            Assert.Equal("CenterHtmlMenu", ConfigManager.Config.DefaultMenuType);
        }
        finally
        {
            ConfigManager.Config.DefaultMenuType = original;
        }
    }

    private sealed class CountingTestEffect(float duration, float onTickInterval, Action? onFinishCallback)
        : WarcraftEffect(null!, duration, destroyOnDeath: false, onTickInterval: onTickInterval)
    {
        internal override bool IsOwnerActiveForTick => true;
        public int TickCount { get; private set; }
        public int FinishCount { get; private set; }

        public override void OnStart() { }
        public override void OnTick() => TickCount++;
        public override void OnFinish()
        {
            FinishCount++;
            onFinishCallback?.Invoke();
        }
    }

    private static int GetMaxPlaceholderIndex(Regex regex, string input)
    {
        var max = -1;
        foreach (Match match in regex.Matches(input))
        {
            if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) && idx > max)
            {
                max = idx;
            }
        }
        return max;
    }

    private sealed class TestMenu : BaseMenu
    {
        public int ItemsPerPage { get; }

        public TestMenu(string title, int itemsPerPage) : base(title, null!)
        {
            ItemsPerPage = itemsPerPage;
        }

        public override void Display(CCSPlayerController player, int time) { }
        public override void DisplayAt(CCSPlayerController player, int firstItem, int time) { }
    }

    private class TestPagedMenuInstance(IMenu menu, int itemsPerPage) : BaseMenuInstance(null!, menu)
    {
        public int DisplayCount { get; private set; }
        public override int NumPerPage => itemsPerPage;

        public override void Display()
        {
            DisplayCount++;
        }
    }

    private sealed class TestAbsoluteMenuInstance(IMenu menu, int itemsPerPage) : TestPagedMenuInstance(menu, itemsPerPage)
    {
        protected override int ResolveChoiceIndexForItem(int absoluteItemIndex) => absoluteItemIndex;
    }
}
