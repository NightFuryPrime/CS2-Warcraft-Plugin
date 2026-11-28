using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;
using WarcraftPlugin.Menu.WarcraftMenu;
using WarcraftPlugin.Models;
using static CounterStrikeSharp.API.Core.BasePlugin;

namespace WarcraftPlugin.Events
{
    internal class EventSystem
    {
        private static class EventUserIdAccessor<T> where T : GameEvent
        {
            internal static readonly bool HasUserIdProperty;
            internal static readonly Func<T, CCSPlayerController> Get;

            static EventUserIdAccessor()
            {
                var prop = typeof(T).GetProperty("Userid", BindingFlags.Public | BindingFlags.Instance);
                if (prop?.GetMethod != null && typeof(CCSPlayerController).IsAssignableFrom(prop.PropertyType))
                {
                    HasUserIdProperty = true;
                    Get = (Func<T, CCSPlayerController>)Delegate.CreateDelegate(typeof(Func<T, CCSPlayerController>), prop.GetMethod);
                }
            }
        }

        [ThreadStatic]
        private static int _lastVictimHealthBeforeDamage;
        [ThreadStatic]
        private static int _hurtDispatchDepth;
        internal static int LastVictimHealthBeforeDamage => _lastVictimHealthBeforeDamage;
        internal static void ResetLastVictimHealthBeforeDamage() => _lastVictimHealthBeforeDamage = -1;

        private readonly WarcraftPlugin _plugin;
        private readonly Config _config;
        private readonly List<GameAction> _gameActions = [];
        private readonly Dictionary<uint, CCSPlayerController> _radarPlayerLookup = [];
        private readonly HurtOtherDeduper _hurtOtherDeduper = new();
        private Timer? _playerSpottedTimer;
        private bool _hasRadarSpotListeners;
        private bool _weaponAcquireHooked;
        private bool _takeDamagePreRegistered;
        private bool _disposed;

        internal EventSystem(WarcraftPlugin plugin, Config config)
        {
            _plugin = plugin;
            _config = config;
        }

        internal void Initialize()
        {
            // middleware
            RegisterEventHandler<EventPlayerSpawn>(PlayerSpawnHandler, HookMode.Pre);
            RegisterEventHandler<EventPlayerHurt>(PlayerHurtHandler, HookMode.Pre);
            RegisterEventHandler<EventPlayerDeath>(PlayerDeathHandler, HookMode.Pre);
            RegisterEventHandler<EventRoundEnd>(RoundEnd, HookMode.Pre);
            RegisterEventHandler<EventRoundStart>(RoundStart, HookMode.Pre);
            RegisterEventHandler<EventPlayerDisconnect>(PlayerDisconnectHandler, HookMode.Pre);
            RegisterEventHandler<EventBombPlanted>(BombPlantedHandler, HookMode.Post);
            RegisterEventHandler<EventBombDefused>(BombDefusedHandler, HookMode.Post);
            RegisterEventHandler<EventItemEquip>(ItemEquipLoadoutHandler, HookMode.Post);
            RegisterEventHandler<EventItemPickup>(ItemPickupLoadoutHandler, HookMode.Post);

            // Pre-mitigation damage listener for evasion, weapon damage reduction, and lethal cheat-death
            _plugin.RegisterListener<Listeners.OnPlayerTakeDamagePre>(OnPlayerTakeDamagePre);
            _takeDamagePreRegistered = true;

            //Virtual functions
            VirtualFunctions.CCSPlayer_ItemServices_CanAcquireFunc.Hook(OnWeaponCanAcquire, HookMode.Pre);
            _weaponAcquireHooked = true;

            //Custom events
            _playerSpottedTimer = _plugin.AddTimer(1, PlayerSpottedOnRadar, TimerFlags.REPEAT);

            //Register event handlers dynamically from classes
            RegisterDynamicEventHandlers();
        }

        internal void OnMapChange()
        {
            _hurtOtherDeduper.Reset();
            _radarPlayerLookup.Clear();
        }

        private HookResult ItemEquipLoadoutHandler(EventItemEquip @event, GameEventInfo info)
        {
            if (@event.Userid != null && @event.Userid.IsValid)
                WeaponInsuranceService.RecordEquippedWeapons(@event.Userid);
            HandleDynamicPostEvent(@event, info);
            return HookResult.Continue;
        }

        private HookResult ItemPickupLoadoutHandler(EventItemPickup @event, GameEventInfo info)
        {
            if (@event.Userid != null && @event.Userid.IsValid)
                WeaponInsuranceService.RecordEquippedWeapons(@event.Userid);
            HandleDynamicPostEvent(@event, info);
            return HookResult.Continue;
        }

        private HookResult OnPlayerTakeDamagePre(CCSPlayerPawn victimPawn, CTakeDamageInfo info)
        {
            if (victimPawn == null || !victimPawn.IsValid || info == null || info.Damage <= 0f)
                return HookResult.Continue;

            var victim = victimPawn.Controller?.Value?.As<CCSPlayerController>();
            if (victim == null || !victim.IsValid || !victim.PawnIsAlive || victimPawn.Health <= 0)
                return HookResult.Continue;

            _lastVictimHealthBeforeDamage = victimPawn.Health;
            WeaponInsuranceService.RecordEquippedWeapons(victim);

            CCSPlayerController attacker = null;
            var attackerEntity = info.Attacker?.Value;
            if (attackerEntity != null && attackerEntity.IsValid)
            {
                var designerName = attackerEntity.DesignerName ?? string.Empty;
                if (designerName == "player" || designerName.Contains("player_pawn", StringComparison.Ordinal))
                {
                    attacker = attackerEntity.As<CCSPlayerPawn>()?.Controller?.Value?.As<CCSPlayerController>();
                }
                else if (designerName == "cs_player_controller")
                {
                    attacker = attackerEntity.As<CCSPlayerController>();
                }
            }

            if (attacker != null && !attacker.IsValid)
                attacker = null;

            var inflictorName = info.Inflictor?.Value is { IsValid: true } inf
                ? (inf.DesignerName ?? string.Empty)
                : string.Empty;

            bool isWorldOrBomb = attacker == null || inflictorName is "planted_c4" or "trigger_hurt";
            bool isEnemyAttacker = attacker != null && attacker.Handle != victim.Handle && !attacker.AllyOf(victim);
            bool isWeaponHit = isEnemyAttacker &&
                               Warcraft.ActiveScriptedDamageKind == null &&
                               inflictorName is not ("hegrenade_projectile" or "inferno" or "molotov_projectile" or "smokegrenade_projectile" or "decoy_projectile" or "flashbang_projectile" or "planted_c4");

            var context = new PreDamageContext(
                Victim: victim,
                VictimPawn: victimPawn,
                Attacker: attacker,
                Info: info,
                IsEnemyAttacker: isEnemyAttacker,
                IsWeaponHit: isWeaponHit,
                IsWorldOrBomb: isWorldOrBomb);

            // 1. Class pre-damage hooks (Shadowblade Evasion, Rogue Smokebomb invulnerability/cheat-death)
            var victimClass = victim.GetWarcraftPlayer()?.GetClass();
            if (victimClass != null)
            {
                var classResult = victimClass.OnTakeDamagePre(victimPawn, info);
                if (classResult >= HookResult.Handled)
                {
                    Warcraft.MarkScriptedDamageBlocked();
                    return classResult;
                }
            }

            // 2. Item pre-damage hooks (TalismanOfEvasion -> DeathboundBulwark)
            var itemResult = ItemManager.OnPlayerTakeDamagePre(in context);
            if (itemResult >= HookResult.Handled)
            {
                Warcraft.MarkScriptedDamageBlocked();
                return itemResult;
            }

            return HookResult.Continue;
        }

        private void RegisterEventHandler<T>(GameEventHandler<T> handler, HookMode hookMode = HookMode.Post) where T : GameEvent
        {
            if (CanAddGameAction(typeof(T), hookMode))
                _plugin.RegisterEventHandler(handler, hookMode);
        }

        private bool CanAddGameAction(Type gameEventType, HookMode hookMode)
        {
            if (typeof(ICustomGameEvent).IsAssignableFrom(gameEventType)) return false;
            if (!_gameActions.Any(x => x.EventType == gameEventType && x.HookMode == hookMode))
            {
                _gameActions.Add(new GameAction { EventType = gameEventType, HookMode = hookMode });
                return true;
            }

            //Event+Hookmode already registered
            return false;
        }

        private void RegisterDynamicEventHandlers()
        {
            foreach (var warcraftClass in _plugin.classManager.GetAllClasses())
            {
                foreach (var gameAction in warcraftClass.GetEventListeners())
                {
                    if (gameAction.EventType == typeof(EventSpottedEnemy) || gameAction.EventType == typeof(EventSpottedByEnemy))
                    {
                        _hasRadarSpotListeners = true;
                    }

                    if (!CanAddGameAction(gameAction.EventType, gameAction.HookMode)) continue;

                    var handlerMethod = typeof(EventSystem).GetMethod(
                        gameAction.HookMode == HookMode.Pre ? nameof(HandleDynamicPreEvent) : nameof(HandleDynamicPostEvent),
                        BindingFlags.Static | BindingFlags.NonPublic
                    ).MakeGenericMethod(gameAction.EventType);
                    var handlerDelegate = Delegate.CreateDelegate(typeof(GameEventHandler<>).MakeGenericType(gameAction.EventType), handlerMethod);
                    var registerMethod = typeof(WarcraftPlugin).GetMethod(nameof(WarcraftPlugin.RegisterEventHandler))
                                                            .MakeGenericMethod(gameAction.EventType);
                    registerMethod.Invoke(_plugin, [handlerDelegate, gameAction.HookMode]);
                }
            }
        }

        private static HookResult HandleDynamicPreEvent<T>(T @event, GameEventInfo info) where T : GameEvent
        {
            return HandleDynamicEvent(@event, info, HookMode.Pre);
        }

        private static HookResult HandleDynamicPostEvent<T>(T @event, GameEventInfo info) where T : GameEvent
        {
            return HandleDynamicEvent(@event, info, HookMode.Post);
        }

        private static HookResult HandleDynamicEvent<T>(T @event, GameEventInfo info, HookMode hookMode) where T : GameEvent
        {
            using var measurement = WarcraftPlugin.Instance?.PerformanceDiagnostics?.Measure(PerformanceMetric.DynamicEvent) ?? default;
            if (EventUserIdAccessor<T>.HasUserIdProperty)
            {
                var userid = EventUserIdAccessor<T>.Get(@event);
                if (userid != null && userid.IsValid)
                {
                    userid.GetWarcraftPlayer()?.GetClass()?.InvokeEvent(@event, hookMode);
                }
            }
            else
            {
                // Invoke true global events (without Userid property) on all players
                foreach (var player in PlayerCache.GetPlayers())
                {
                    if (player != null && player.IsValid)
                        player.GetWarcraftPlayer()?.GetClass()?.InvokeEvent(@event, hookMode);
                }
            }
            return HookResult.Continue;
        }

        private HookResult OnWeaponCanAcquire(DynamicHook hook)
        {
            var services = hook.GetParam<CCSPlayer_ItemServices>(0);
            if (services == null || services.Pawn?.Value == null || services.Pawn.Value.Controller?.Value == null)
                return HookResult.Continue;

            CCSPlayerController client = services.Pawn.Value.Controller.Value.As<CCSPlayerController>();

            if (client == null || !client.IsValid || !client.PawnIsAlive)
                return HookResult.Continue;

            var warcraftClass = client.GetWarcraftPlayer()?.GetClass();
            if (warcraftClass == null || warcraftClass.WeaponWhitelist.Count == 0)
                return HookResult.Continue;

            var itemView = hook.GetParam<CEconItemView>(1);
            if (itemView == null)
                return HookResult.Continue;

            CCSWeaponBaseVData vdata = VirtualFunctions.GetCSWeaponDataFromKeyFunc.Invoke(-1, itemView.ItemDefinitionIndex.ToString());
            if (vdata == null || string.IsNullOrEmpty(vdata.Name))
                return HookResult.Continue;

            // Weapon is restricted
            if (!warcraftClass.WeaponWhitelist.Any(whitelistName => vdata.Name.Contains(whitelistName, StringComparison.OrdinalIgnoreCase)))
            {
                hook.SetReturn(AcquireResult.InvalidItem);
                return HookResult.Stop;
            }

            return HookResult.Continue;
        }

        private void PlayerSpottedOnRadar()
        {
            if (!_hasRadarSpotListeners)
                return;

            var players = PlayerCache.GetPlayers();
            _radarPlayerLookup.Clear();

            foreach (var player in players)
            {
                if (player != null && player.IsValid)
                    _radarPlayerLookup[player.Index] = player;
            }

            foreach (var spottedPlayer in players)
            {
                if (!spottedPlayer.IsAlive()) continue;

                var pawn = spottedPlayer.PlayerPawn.Value;
                if (pawn == null || !pawn.IsValid) continue;

                var spottedByMask = pawn.EntitySpottedState.SpottedByMask;

                for (int i = 0; i < spottedByMask.Length; i++)
                {
                    uint mask = spottedByMask[i];
                    int baseId = i * 32;

                    while (mask != 0)
                    {
                        int playerIndex = baseId + BitOperations.TrailingZeroCount(mask) + 1; // Offset by 1 to match the 1-based index

                        if (_radarPlayerLookup.TryGetValue((uint)playerIndex, out var spottedByPlayer) && spottedByPlayer.IsAlive())
                        {
                            var spottedPlayerClass = spottedPlayer.GetWarcraftPlayer()?.GetClass();
                            var spottedByPlayerClass = spottedByPlayer.GetWarcraftPlayer()?.GetClass();

                            var eventSpottedByEnemy = new EventSpottedByEnemy() { UserId = spottedByPlayer };
                            var eventSpottedEnemy = new EventSpottedEnemy() { UserId = spottedPlayer };

                            spottedPlayerClass?.InvokeEvent(eventSpottedByEnemy, HookMode.Pre);
                            spottedByPlayerClass?.InvokeEvent(eventSpottedEnemy, HookMode.Pre);
                            spottedPlayerClass?.InvokeEvent(eventSpottedByEnemy);
                            spottedByPlayerClass?.InvokeEvent(eventSpottedEnemy);
                        }

                        mask &= mask - 1;
                    }
                }
            }
        }

        private HookResult RoundEnd(EventRoundEnd @event, GameEventInfo info)
        {
            using var measurement = _plugin.PerformanceDiagnostics?.Measure(PerformanceMetric.RoundEndEvent) ?? default;
            foreach (var p in PlayerCache.GetPlayers())
            {
                if (p == null || !p.IsValid)
                    continue;

                WarcraftPlugin.Instance.EffectManager.DestroyEffects(p, EffectDestroyFlags.OnRoundEnd);
                var wcPlayer = p.GetWarcraftPlayer();
                wcPlayer?.MarkQueuedClassChangeReady();
                wcPlayer?.GetClass()?.InvokeEvent(@event, HookMode.Pre);
            }

            var teamWinner = (CsTeam)@event.Winner;
            if (teamWinner is CsTeam.Terrorist or CsTeam.CounterTerrorist)
            {
                foreach (var player in PlayerCache.GetPlayers())
                {
                    if (player == null || !player.IsValid || player.Team != teamWinner || player.ControllingBot)
                        continue;

                    if (_plugin.XpSystem.AddXp(player, _config.XpPerRoundWin))
                    {
                        player.PrintToChat(_plugin.Localizer["xp.roundwin", _config.XpPerRoundWin]);
                    }
                }
            }

            _plugin.QueueDirtyPlayerFlush("round-end");
            return HookResult.Continue;
        }

        private HookResult RoundStart(EventRoundStart @event, GameEventInfo info)
        {
            using var measurement = _plugin.PerformanceDiagnostics?.Measure(PerformanceMetric.RoundStartEvent) ?? default;
            foreach (var player in PlayerCache.GetPlayers())
            {
                if (player == null || !player.IsValid || player.ControllingBot)
                    continue;

                var warcraftPlayer = player.GetWarcraftPlayer();
                var warcraftClass = warcraftPlayer?.GetClass();

                if (warcraftClass != null)
                {
                    warcraftClass.InvokeEvent(@event, HookMode.Pre);

                    Server.NextFrame(() =>
                    {
                        warcraftClass.ResetCooldowns();
                    });

                    if (player.IsBot)
                        continue;

                    if (AbilityProgression.GetFreeSkillPoints(warcraftPlayer) > 0)
                    {
                        SkillsMenu.Show(warcraftPlayer);
                    }
                    else
                    {
                        var message = $"{warcraftClass.LocalizedDisplayName} ({warcraftPlayer.currentLevel})\n" +
                        (warcraftPlayer.IsMaxLevel ? "" : $"{_plugin.Localizer["xp.current"]}: {warcraftPlayer.currentXp}/{warcraftPlayer.amountToLevel}\n");

                        player.PrintToCenter(message);
                    }

                    warcraftPlayer.PrintItemsOwned();

                    if (!warcraftPlayer.IsMaxLevel)
                    {
                        player.PrintToChat($" {_plugin.Localizer["xp.roundinfo",
                            warcraftClass.LocalizedDisplayName,
                            warcraftPlayer.currentLevel,
                            warcraftPlayer.currentXp,
                            warcraftPlayer.amountToLevel]}");
                    }

                    bool classChangePending =
                        !string.IsNullOrEmpty(warcraftPlayer.DesiredClass) &&
                        !warcraftPlayer.DesiredClass.Equals(warcraftClass.InternalName, StringComparison.OrdinalIgnoreCase);

                    if (!classChangePending)
                    {
                        AbilityBenefitAnnouncer.SendRoundSummary(player, warcraftPlayer);
                    }
                }
            }
            return HookResult.Continue;
        }

        private HookResult PlayerHurtHandler(EventPlayerHurt @event, GameEventInfo _)
        {
            using var measurement = _plugin.PerformanceDiagnostics?.Measure(PerformanceMetric.PlayerHurtEvent) ?? default;
            var victim = @event.Userid;
            var attacker = @event.Attacker;
            _hurtDispatchDepth++;
            try
            {
                using var scriptedHurtScope = Warcraft.TryBeginScriptedHurtDispatch(
                    attacker?.IsValid == true ? attacker.Handle : IntPtr.Zero,
                    victim?.IsValid == true ? victim.Handle : IntPtr.Zero,
                    Server.CurrentTime);

                var attackingClass = attacker?.GetWarcraftPlayer()?.GetClass();

                if (attackingClass != null && attacker?.IsValid == true && victim?.IsValid == true)
                {
                    if (attackingClass.GetKillFeedTick() != Server.CurrentTime)
                        attackingClass.ResetKillFeedIcon();

                    if (_hurtOtherDeduper.ShouldProcess(attacker.Handle, victim.Handle, @event.Weapon, Server.CurrentTime))
                    {
                        var hurtOtherEvent = new EventPlayerHurtOther(@event.Handle);
                        attackingClass.InvokeEvent(hurtOtherEvent, HookMode.Pre);

                        ItemManager.OnPlayerHurtOther(hurtOtherEvent);
                        attackingClass.InvokeEvent(hurtOtherEvent);
                    }
                }

                if (victim?.IsValid == true)
                {
                    victim.GetWarcraftPlayer()?.GetClass()?.InvokeEvent(@event, HookMode.Pre);
                    ItemManager.OnPlayerHurt(@event);
                }

                return HookResult.Continue;
            }
            finally
            {
                _hurtDispatchDepth = Math.Max(0, _hurtDispatchDepth - 1);
                if (_hurtDispatchDepth == 0)
                {
                    ResetLastVictimHealthBeforeDamage();
                }
            }
        }

        private HookResult PlayerSpawnHandler(EventPlayerSpawn @event, GameEventInfo info)
        {
            using var measurement = _plugin.PerformanceDiagnostics?.Measure(PerformanceMetric.PlayerSpawnEvent) ?? default;
            var player = @event.Userid;

            var warcraftPlayer = player?.GetWarcraftPlayer();

            if (warcraftPlayer != null)
            {
                var warcraftClass = warcraftPlayer.GetClass();
                if (warcraftPlayer.ShouldApplyQueuedClassChange(warcraftClass?.InternalName))
                {
                    WarcraftPlugin.Instance.EffectManager.DestroyEffects(player, EffectDestroyFlags.OnChangingRace);
                    WarcraftPlugin.Instance.EffectManager.DestroyEffects(player, EffectDestroyFlags.OnSpawn);
                    DerivedPlayerStateManager.ResetPlayer(player);
                    _ = HandleSpawnClassChangeAsync(player, warcraftPlayer.DesiredClass);
                    return HookResult.Continue;
                }

                WarcraftPlugin.Instance.EffectManager.DestroyEffects(player, EffectDestroyFlags.OnSpawn);
                DerivedPlayerStateManager.ResetPlayer(player);

                if (player.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist)
                    warcraftClass?.InvokeEvent(@event, HookMode.Pre);

                Server.NextFrame(() => WarcraftPlugin.RefreshPlayerName(player));

                RunWhenPawnReady(player, () =>
                {
                    if (!player.IsAlive() || player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                        return;

                    var refreshedPlayer = player.GetWarcraftPlayer();
                    var refreshedClass = refreshedPlayer?.GetClass();

                    refreshedClass?.SetDefaultAppearance();
                    refreshedPlayer?.ApplyItems();
                    WeaponInsuranceService.HandlePlayerSpawn(player);
                    WeaponInsuranceService.RecordEquippedWeapons(player);
                });
            }

            return HookResult.Continue;
        }

        private async Task HandleSpawnClassChangeAsync(CCSPlayerController player, string desiredClass)
        {
            if (player == null || string.IsNullOrWhiteSpace(desiredClass))
                return;

            var playerLabel = player.IsValid ? player.GetRealPlayerName() : "unknown";

            try
            {
                await WarcraftPlugin.Instance.ChangeClass(player, desiredClass, applyPreservedItems: false);

                Server.NextFrame(() =>
                {
                    if (player == null || !player.IsValid)
                        return;

                    WarcraftPlugin.Instance.EffectManager.DestroyEffects(player, EffectDestroyFlags.OnSpawn);
                    DerivedPlayerStateManager.ResetPlayer(player);

                    var refreshedPlayer = player.GetWarcraftPlayer();
                    var refreshedClass = refreshedPlayer?.GetClass();

                    if (player.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist)
                        refreshedClass?.OnPlayerSpawned();

                    WarcraftPlugin.RefreshPlayerName(player);

                    RunWhenPawnReady(player, () =>
                    {
                        if (!player.IsAlive() || player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                            return;

                        var readyPlayer = player.GetWarcraftPlayer();
                        var readyClass = readyPlayer?.GetClass();

                        readyClass?.SetDefaultAppearance();
                        readyPlayer?.ApplyItems();
                        WeaponInsuranceService.HandlePlayerSpawn(player);
                        WeaponInsuranceService.RecordEquippedWeapons(player);
                    });
                });
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(HandleSpawnClassChangeAsync), $"Spawn-time class change failed for '{playerLabel}' -> '{desiredClass}'.", ex);
                Console.WriteLine($"[WarcraftPlugin] Error while handling spawn class change: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        private HookResult PlayerDeathHandler(EventPlayerDeath @event, GameEventInfo info)
        {
            using var measurement = _plugin.PerformanceDiagnostics?.Measure(PerformanceMetric.PlayerDeathEvent) ?? default;
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            var headshot = @event.Headshot;
            var assister = @event.Assister;

            if (victim == null) return HookResult.Continue;

            if (attacker != null && attacker.IsValid && victim.IsValid && attacker != victim && !attacker.ControllingBot)
            {
                var killerClass = attacker.GetWarcraftPlayer()?.GetClass();
                var killEvent = new EventPlayerKilledOther(@event.Handle);
                killerClass?.InvokeEvent(killEvent, HookMode.Pre);
                killerClass?.InvokeEvent(killEvent);
                var weaponName = @event.Weapon;

                if (!attacker.AllyOf(victim))
                    _plugin.XpSystem.CalculateAndAddKillXp(
                        attacker,
                        victim,
                        weaponName,
                        headshot
                    );
            }

            if (_config.XpPerAssist > 0 && attacker != null && assister != null && assister.IsValid && assister != attacker && assister != victim && !assister.AllyOf(victim) && assister.AllyOf(attacker))
            {
                _plugin.XpSystem.AddXpWithMessage(assister, _config.XpPerAssist, "xp.assist", victim.PlayerName);
            }

            if (victim.IsValid)
            {
                victim.GetWarcraftPlayer()?.MarkQueuedClassChangeReady();
                var attackerClass = attacker?.IsValid == true ? attacker.GetWarcraftPlayer()?.GetClass() : null;
                var victimClass = victim.GetWarcraftPlayer()?.GetClass();
                WarcraftPlugin.Instance.EffectManager.DestroyEffects(victim, EffectDestroyFlags.OnDeath);
                victimClass?.InvokeEvent(@event, HookMode.Pre);
                @event.Weapon = attackerClass?.GetKillFeedIcon()?.ToString() ?? @event.Weapon;
            }

            WeaponInsuranceService.HandlePlayerDeath(victim);

            return HookResult.Continue;
        }

        private HookResult PlayerDisconnectHandler(EventPlayerDisconnect @event, GameEventInfo info)
        {
            using var measurement = _plugin.PerformanceDiagnostics?.Measure(PerformanceMetric.PlayerDisconnectEvent) ?? default;
            var player = @event.Userid;
            if (player != null && player.IsValid)
            {
                _plugin.CleanupDisconnectedPlayer(player, player.Slot);
            }
            return HookResult.Continue;
        }

        private HookResult BombPlantedHandler(EventBombPlanted @event, GameEventInfo info)
        {
            if (_config.XpPerBombPlant > 0)
            {
                var planter = @event.Userid;
                if (planter != null && planter.IsValid && planter.Team == CsTeam.Terrorist)
                {
                    _plugin.XpSystem.AddXpWithMessage(planter, _config.XpPerBombPlant, "xp.bomb.plant");
                }
            }

            HandleDynamicPostEvent(@event, info);
            return HookResult.Continue;
        }

        private HookResult BombDefusedHandler(EventBombDefused @event, GameEventInfo info)
        {
            if (_config.XpPerBombDefuse > 0)
            {
                var defuser = @event.Userid;
                if (defuser != null && defuser.IsValid && defuser.Team == CsTeam.CounterTerrorist)
                {
                    _plugin.XpSystem.AddXpWithMessage(defuser, _config.XpPerBombDefuse, "xp.bomb.defuse");
                }
            }

            HandleDynamicPostEvent(@event, info);
            return HookResult.Continue;
        }

        private void RunWhenPawnReady(CCSPlayerController player, Action action, int attempt = 0)
        {
            const int maxAttempts = 20;

            if (player == null || !player.IsValid || action == null)
            {
                return;
            }

            var pawn = player.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid || pawn.CBodyComponent == null)
            {
                if (attempt >= maxAttempts)
                {
                    return;
                }

                Server.NextFrame(() => RunWhenPawnReady(player, action, attempt + 1));
                return;
            }

            action();
        }

        internal void Dispose()
        {
            if (_disposed)
                return;

            _playerSpottedTimer?.Kill();
            _playerSpottedTimer = null;

            if (_takeDamagePreRegistered)
            {
                _plugin.RemoveListener<Listeners.OnPlayerTakeDamagePre>(OnPlayerTakeDamagePre);
                _takeDamagePreRegistered = false;
            }

            if (_weaponAcquireHooked)
            {
                VirtualFunctions.CCSPlayer_ItemServices_CanAcquireFunc.Unhook(OnWeaponCanAcquire, HookMode.Pre);
                _weaponAcquireHooked = false;
            }

            _disposed = true;
        }
    }
}
