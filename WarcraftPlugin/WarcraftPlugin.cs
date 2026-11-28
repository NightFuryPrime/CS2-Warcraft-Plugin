using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using CS2MenuManager.API.Class;
using MenuApi = CS2MenuManager.API.Class.MenuManager;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Text.Json.Serialization;
using WarcraftPlugin.Adverts;
using WarcraftPlugin.Classes;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Core.Preload;
using WarcraftPlugin.Events;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Items;
using WarcraftPlugin.lang;
using WarcraftPlugin.Menu;
using WarcraftPlugin.Menu.WarcraftMenu;
using WarcraftPlugin.Models;
using WarcraftPlugin.Diagnostics;
using WarcraftDatabase = WarcraftPlugin.Core.Database;

namespace WarcraftPlugin
{
    public class Config : BasePluginConfig
    {
        [JsonPropertyName("ConfigVersion")] public override int Version { get; set; } = 11;
        [JsonPropertyName("DeactivatedClasses")] public string[] DeactivatedClasses { get; set; } = [];
        [JsonPropertyName("ShowCommandAdverts")] public bool ShowCommandAdverts { get; set; } = true;
        [JsonPropertyName("DefaultClass")] public string DefaultClass { get; set; } = "ranger";
        [JsonPropertyName("DisableNamePrefix")] public bool DisableNamePrefix { get; set; } = false;
        [JsonPropertyName("XpPerKill")] public float XpPerKill { get; set; } = 10;
        [JsonPropertyName("XpHeadshotModifier")] public float XpHeadshotModifier { get; set; } = 0.15f;
        [JsonPropertyName("XpKnifeModifier")] public float XpKnifeModifier { get; set; } = 0.25f;
        [JsonPropertyName("XpPerRoundWin")] public int XpPerRoundWin { get; set; } = 30;
        [JsonPropertyName("XpPerAssist")] public int XpPerAssist { get; set; } = 5;
        [JsonPropertyName("XpPerBombPlant")] public int XpPerBombPlant { get; set; } = 15;
        [JsonPropertyName("XpPerBombDefuse")] public int XpPerBombDefuse { get; set; } = 20;
        [JsonPropertyName("EnableLevelDifferenceXp")] public bool EnableLevelDifferenceXp { get; set; } = true;
        [JsonPropertyName("MatchReset")] public bool MatchReset { get; set; } = false;
        [JsonPropertyName("SaveIntervalSeconds")] public int SaveIntervalSeconds { get; set; } = 120;
        [JsonPropertyName("MaxInventoryItems")] public int MaxInventoryItems { get; set; } = 2;
        [JsonPropertyName("EnableBotUltimates")] public bool EnableBotUltimates { get; set; } = true;
        [JsonPropertyName("TotalLevelRequired")]
        public Dictionary<string, int> TotalLevelRequired { get; set; } = new()
        {
            {"shadowblade", 50}, {"dwarf_engineer", 60}, {"death_weaver", 70},
            {"silent_assassin", 80}, {"hammerstorm", 90}, {"sacred_warrior", 100}
        };
        [JsonPropertyName("ItemOverrides")]
        public Dictionary<string, Dictionary<string, object>> ItemOverrides { get; set; } =
            Shop.CreateDefaultItemOverrides();

        [JsonPropertyName("EnableDebugLogs")] public bool EnableDebugLogs { get; set; } = false;
        [JsonPropertyName("DefaultMenuScale")] public string DefaultMenuScale { get; set; } = MenuPreferenceResolver.SafeDefault.Scale.ToString();
        [JsonPropertyName("DefaultWarcraftMenuType")] public string DefaultWarcraftMenuType { get; set; } = MenuPreferenceResolver.SafeDefault.Type.ToString();

    }

    public static class WarcraftPlayerExtensions
    {
        public static WarcraftPlayer GetWarcraftPlayer(this CCSPlayerController player)
        {
            return WarcraftPlugin.Instance.GetWcPlayer(player);
        }
    }

    [MinimumApiVersion(381)]
    public class WarcraftPlugin : BasePlugin, IPluginConfig<Config>
    {
        private static WarcraftPlugin _instance;
        public static WarcraftPlugin Instance => _instance;

        public override string ModuleName => "Warcraft";
        public override string ModuleVersion => "4.3.1";
        internal DebugCapture? DebugCapture { get; private set; }

        public const int MaxLevel = 16;
        public const int MaxSkillLevel = 5;
        public const int MaxUltimateLevel = 1;

        private readonly ConcurrentDictionary<IntPtr, WarcraftPlayer> WarcraftPlayers = new();
        private EventSystem _eventSystem;
        internal XpSystem XpSystem;
        internal ClassManager classManager;
        public EffectManager EffectManager;
        internal CooldownManager CooldownManager;
        internal BotUltimateController BotUltimateController;
        internal AdvertManager AdvertManager;
        internal PerformanceDiagnostics PerformanceDiagnostics;
        private WarcraftDatabase _database;
        private Timer _saveClientsTimer;
        private Timer _queuePressureTimer;
        private readonly ConcurrentDictionary<ulong, MenuPreference> _menuPreferences = new();
        private readonly ConcurrentDictionary<ulong, byte> _classMenuLoads = new();
        private readonly ConcurrentDictionary<IntPtr, byte> _classChangesInFlight = new();

        public Config Config { get; set; } = null!;

        internal int DatabasePendingQueueDepth => _database?.PendingQueueDepth ?? 0;
        internal int DatabaseDirtyCount => _database?.DirtyCount ?? 0;
        internal WarcraftDatabase Database => _database;

        internal WarcraftPlayer GetWcPlayer(CCSPlayerController player)
        {
            if (player == null || !player.IsValid) return null;

            WarcraftPlayers.TryGetValue(player.Handle, out var wcPlayer);

            return wcPlayer;
        }

        internal void SetWcPlayer(CCSPlayerController player, WarcraftPlayer wcPlayer)
        {
            if (player == null || !player.IsValid)
                return;

            if (wcPlayer == null)
            {
                WarcraftPlayers.TryRemove(player.Handle, out _);
            }
            else
            {
                WarcraftPlayers[player.Handle] = wcPlayer;
            }
        }

        internal MenuPreference GetMenuPreference(CCSPlayerController player)
        {
            if (player != null && _menuPreferences.TryGetValue(GetMenuPreferenceKey(player), out var preference))
                return preference;

            return MenuPreferenceResolver.FromConfig(Config);
        }

        internal void SaveMenuPreference(CCSPlayerController player, MenuPreference preference)
        {
            if (player == null || !player.IsValid)
                return;

            _menuPreferences[GetMenuPreferenceKey(player)] = preference;
        }

        private static ulong GetMenuPreferenceKey(CCSPlayerController player)
        {
            if (player?.SteamID > 0)
                return player.SteamID;

            return unchecked((ulong)(player?.Handle.ToInt64() ?? 0));
        }

        private WarcraftPlayer RemoveWcPlayerByIdentity(int slot, IntPtr handle)
        {
            WarcraftPlayer removedPlayer = null;

            foreach (var entry in WarcraftPlayers)
            {
                var wcPlayer = entry.Value;
                if (wcPlayer == null)
                    continue;

                var slotMatches = slot >= 0 && wcPlayer.CapturedSlot == slot;
                var handleMatches = handle != IntPtr.Zero && (entry.Key == handle || wcPlayer.CapturedHandle == handle);
                if (!slotMatches && !handleMatches)
                    continue;

                if (WarcraftPlayers.TryRemove(entry.Key, out var removed))
                {
                    removedPlayer ??= removed;
                }
            }

            if (removedPlayer == null && handle != IntPtr.Zero && WarcraftPlayers.TryRemove(handle, out var byHandle))
            {
                removedPlayer = byHandle;
            }

            return removedPlayer;
        }

        private WarcraftPlayer CreateBotPlayer(CCSPlayerController player)
        {
            var classes = classManager.GetAllClasses();
            var randomClass = classes[Random.Shared.Next(classes.Length)];

            var info = new ClassInformation
            {
                SteamId = 0,
                RaceName = randomClass.InternalName,
                CurrentXp = 0,
                CurrentLevel = 0,
                AmountToLevel = XpSystem.GetXpForLevel(0)
            };

            var wcPlayer = new WarcraftPlayer(player);
            wcPlayer.LoadClassInformation(info, XpSystem);
            AbilityProgression.AutoSpendSkillPoints(wcPlayer);
            return wcPlayer;
        }

        private WarcraftPlayer GetOrCreateBotWcPlayer(CCSPlayerController player)
        {
            if (player == null || !player.IsValid || !player.IsBot)
                return null;

            var wcPlayer = GetWcPlayer(player);
            if (wcPlayer != null)
                return wcPlayer;

            wcPlayer = CreateBotPlayer(player);
            SetWcPlayer(player, wcPlayer);
            return wcPlayer;
        }

        internal static void RefreshPlayerName(CCSPlayerController player)
        {
            if (player == null || !player.IsValid || Instance == null) return;
            if (Instance.Config.DisableNamePrefix) return;

            ApplyFormattedPlayerName(player);

            Instance.AddTimer(1f, () =>
            {
                if (player == null || !player.IsValid || Instance == null || Instance.Config.DisableNamePrefix) return;
                ApplyFormattedPlayerName(player);
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        private static void ApplyFormattedPlayerName(CCSPlayerController player)
        {
            var warcraftPlayer = Instance?.GetWcPlayer(player);
            var warcraftClass = warcraftPlayer?.GetClass();
            if (warcraftPlayer == null || warcraftClass == null)
                return;

            var playerNameClean = player.GetRealPlayerName();
            var playerNameWithPrefix = $"{warcraftPlayer.GetLevel()} [{warcraftClass.LocalizedDisplayName}] {playerNameClean}";

            player.PlayerName = playerNameWithPrefix;
            Utilities.SetStateChanged(player, "CBasePlayerController", "m_iszPlayerName");
        }

        public override void Load(bool hotReload)
        {
            base.Load(hotReload);
            _instance = this;
            PersistentLogger.Initialize(ModuleDirectory);
            DebugCapture = new DebugCapture(ModuleDirectory);
            if (Config.EnableDebugLogs && DebugCapture.Start(DebugOptions.Startup, null, out var captureStatus))
                PersistentLogger.Info(nameof(DebugCapture), captureStatus, mirrorConsole: true);
            PersistentLogger.Info(nameof(WarcraftPlugin), $"Loading {ModuleName} v{ModuleVersion} (hotReload={hotReload}).", mirrorConsole: true);

            if (!string.IsNullOrEmpty(Server.MapName) && !hotReload)
            {
                //Plugin loaded using 'css_plugins load', resources potentially not precached
                Server.PrintToChatAll($" {ChatColors.Green}Warcraft {ChatColors.Red}loaded after map start, {ChatColors.Orange}reload the map {ChatColors.Red}to avoid errors.");
            }

            Localizer = LocalizerMiddleware.Load(Localizer, ModuleDirectory);

            MenuApi.ReloadConfig();
            CS2MenuManager.API.Menu.WasdMenuStateManager.RegisterEvents(this);

            XpSystem = new XpSystem(this, Config, Localizer);
            XpSystem.GenerateXpCurve(110, 1.07f, MaxLevel);

            classManager = new ClassManager();
            classManager.Initialize(ModuleDirectory, Config);

            _database = new WarcraftDatabase();
            _database.Initialize(ModuleDirectory);

            EffectManager = new EffectManager();
            EffectManager.Initialize();

            PerformanceDiagnostics = new PerformanceDiagnostics(this);

            CooldownManager = new CooldownManager();
            CooldownManager.Initialize();

            if (Config.EnableBotUltimates)
            {
                BotUltimateController = new BotUltimateController();
                BotUltimateController.Initialize();
            }

            if (Config.ShowCommandAdverts)
            {
                AdvertManager = new AdvertManager();
                AdvertManager.Initialize();
            }

            List<string> ultimateAliases =
            [
                "ultimate", "ult",
                ..Localizer["command.ultimate"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in ultimateAliases)
                AddUniqueCommand(alias, "ultimate", UltimatePressed);

            List<string> classAliases =
            [
                "changerace", "changeclass", "race", "class", "rpg", "cr",
                ..Localizer["command.changeclass"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in classAliases)
                AddUniqueCommand(alias, "change class", (player, _) => ShowClassMenu(player));

            List<string> resetAliases =
            [
                "reset", "resetskills", "resetskillpoints",
                ..Localizer["command.reset"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in resetAliases)
                AddUniqueCommand(alias, "reset skills", CommandResetSkills);

            List<string> factoryResetAliases =
            [
                "factoryreset", "fullreset", "resetlevels",
                ..Localizer["command.factoryreset"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in factoryResetAliases)
                AddUniqueCommand(alias, "reset levels", CommandFactoryReset);

            List<string> addXpAliases =
                [
                "addxp", "givexp", "xpadd",
                ..Localizer["command.addxp"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in addXpAliases)
                AddUniqueCommand(alias, "addxp", CommandAddXp);

            List<string> skillsAliases =
            [
                "skills", "level",
                ..Localizer["command.skills"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in skillsAliases)
                AddUniqueCommand(alias, "skills", (player, _) => ShowSkillsMenu(player));

            List<string> shopAliases =
            [
                "shopmenu", "shop", "buymenu",
                ..Localizer["command.shopmenu"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in shopAliases)
                AddUniqueCommand(alias, "open item shop", (player, _) => ShowShopMenu(player));

            List<string> infoAliases =
            [
                "info", "wcinfo",
                ..Localizer["command.info"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in infoAliases)
                AddUniqueCommand(alias, "show warcraft info", CommandPlayerInfo);

            List<string> helpAliases =
            [
                "rpg_help", "commands", "wcs", "war3menu",
                ..Localizer["command.help"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in helpAliases)
                AddUniqueCommand(alias, "list all commands", CommandHelp);

            List<string> cooldownAliases =
            [
                "cooldown.test", "testcooldowns",
                ..Localizer["command.cooldown.test"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ];
            foreach (var alias in cooldownAliases)
                AddUniqueCommand(alias, "run cooldown diagnostics", CommandCooldownDiagnostics);

            AddUniqueCommand("perf.capture", "capture Warcraft performance diagnostics", CommandPerformanceCapture);
            AddUniqueCommand("css_wcdebug", "start or stop a Warcraft debug capture", CommandDebugCapture);
#if WC_SMOKETEST
            AddUniqueCommand("wc_smoketest", "run live server smoke tests (server console only)", CommandSmokeTest);
#endif

            RegisterListener<Listeners.OnClientPutInServer>(OnClientPutInServerHandler);
            RegisterListener<Listeners.OnMapStart>(OnMapStartHandler);
            RegisterListener<Listeners.OnMapEnd>(OnMapEndHandler);
            RegisterListener<Listeners.OnClientDisconnect>(OnClientDisconnectHandler);

            RegisterListener<Listeners.OnServerPrecacheResources>((manifest) =>
            {
                using var debug = DebugTrace.Begin();
                void Precache(string asset)
                {
                    manifest.AddResource(asset);
                    if (debug.Includes(DebugCategory.Models) &&
                        Warcraft.ModelAsset(asset) is { } model && model.EndsWith(".vmdl", StringComparison.OrdinalIgnoreCase))
                        debug.Log(DebugCategory.Models, "model.precache", "requested", "resource_manifest", new(Asset: model));
                }

                //Models - kept here for backwards compatibility
                Precache("models/props/de_dust/hr_dust/dust_crates/dust_crate_style_01_32x32x32.vmdl");
                Precache("models/tools/bullet_hit_marker.vmdl");
                Precache("models/generic/bust_02/bust_02_a.vmdl"); //destructable prop
                Precache("models/weapons/w_muzzlefireshape.vmdl"); //fireball
                Precache("models/anubis/structures/pillar02_base01.vmdl"); //spring trap
                manifest.AddResource("sounds/physics/body/body_medium_break3.vsnd");

                //preload class specific resources
                foreach (var resources in classManager.GetAllClasses().SelectMany(x => x.PreloadResources).ToList())
                {
                    Precache(resources);
                }

                foreach (var resource in classManager.GetCustomHeroResources())
                {
                    Precache(resource);
                }

                foreach (var p in Particles.Paths)
                {
                    manifest.AddResource(p);
                }

            });

            StartSaveClientsTimer();
            StartQueuePressureMonitor();

            _eventSystem = new EventSystem(this, Config);
            _eventSystem.Initialize();

            VolumeFix.Load();

            if (hotReload)
            {
                Server.NextFrame(() =>
                {
                    foreach (var connectedPlayer in Utilities.GetPlayers())
                    {
                        if (connectedPlayer != null && connectedPlayer.IsValid && GetWcPlayer(connectedPlayer) == null)
                        {
                            OnClientPutInServerHandler(connectedPlayer.Slot);
                        }
                    }
                });
            }

        }

        private void AddUniqueCommand(string name, string description, CommandInfo.CommandCallback method)
        {
            if (!CommandDefinitions.Any(x => x.Name == name))
            {
                AddCommand(name, description, method);
            }
        }

        private void ShowSkillsMenu(CCSPlayerController player)
        {
            SkillsMenu.Show(GetWcPlayer(player));
        }

        private void ShowClassMenu(CCSPlayerController player)
        {
            if (player == null || !player.IsValid || player.IsBot)
                return;

            var steamId = (long)player.SteamID;
            if (steamId <= 0)
                return;

            var key = GetMenuPreferenceKey(player);
            if (!_classMenuLoads.TryAdd(key, 0))
                return;

            var expectedHandle = player.Handle;
            PlayerProgressSnapshot? latestSnapshot = PlayerProgressSnapshot.TryCreate(player, out var snapshot)
                ? snapshot
                : null;

            FireAndForget(ShowClassMenuAsync(player, expectedHandle, steamId, key, latestSnapshot), nameof(ShowClassMenu));
        }

        private async Task ShowClassMenuAsync(
            CCSPlayerController player,
            IntPtr expectedHandle,
            long steamId,
            ulong key,
            PlayerProgressSnapshot? latestSnapshot)
        {
            try
            {
                var databaseClassInformation = await _database.LoadClassInformationFromDatabase(steamId, latestSnapshot);
                Server.NextFrame(() =>
                {
                    if (player == null || !player.IsValid || player.Handle != expectedHandle || (long)player.SteamID != steamId)
                        return;

                    ClassMenu.Show(player, databaseClassInformation);
                });
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(ShowClassMenu), "Failed to load class information for the class menu.", ex);
                Console.WriteLine($"[WarcraftPlugin] Error in ShowClassMenu: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                Server.NextFrame(() =>
                {
                    if (player == null || !player.IsValid || player.Handle != expectedHandle)
                        return;

                    player.PrintToChat($" {ChatColors.Red}Error loading class menu. Please try again later.");
                });
            }
            finally
            {
                _classMenuLoads.TryRemove(key, out _);
            }
        }

        private void ShowShopMenu(CCSPlayerController player)
        {
            var wcPlayer = GetWcPlayer(player);
            if (wcPlayer != null)
                ShopMenu.Show(wcPlayer);
        }

        [RequiresPermissions("@css/root")]
        private void CommandCooldownDiagnostics(CCSPlayerController admin, CommandInfo commandInfo)
        {
            if (admin != null && !admin.IsValid)
                return;

            CooldownDiagnostics.Run(admin, commandInfo.ReplyToCommand);
        }

        [RequiresPermissions("@css/root")]
        private void CommandPerformanceCapture(CCSPlayerController admin, CommandInfo commandInfo)
        {
            if (admin != null && !admin.IsValid)
                return;

            var durationArgument = commandInfo.ArgByIndex(1);
            if (string.Equals(durationArgument, "stop", StringComparison.OrdinalIgnoreCase))
            {
                PerformanceDiagnostics.Stop(out var stopReport);
                commandInfo.ReplyToCommand(stopReport);
                return;
            }

            var seconds = 60;
            if (!string.IsNullOrWhiteSpace(durationArgument) && !int.TryParse(durationArgument, out seconds))
            {
                commandInfo.ReplyToCommand("Usage: !perf.capture [seconds, 10-300 | stop]");
                return;
            }

            if (seconds is < 10 or > 300)
            {
                commandInfo.ReplyToCommand("Usage: !perf.capture [seconds, 10-300 | stop]");
                return;
            }

            PerformanceDiagnostics.Start(seconds, admin, out var message);
            commandInfo.ReplyToCommand(message);
        }

        internal static bool CanManageDebugCapture(bool serverConsole, bool validClient, bool hasRoot) =>
            serverConsole || (validClient && hasRoot);

        private void CommandDebugCapture(CCSPlayerController? caller, CommandInfo command)
        {
            var valid = caller?.IsValid == true;
            if (!CanManageDebugCapture(caller == null, valid,
                    valid && AdminManager.PlayerHasPermissions(caller!, "@css/root")))
            {
                command.ReplyToCommand("Warcraft debug capture requires @css/root.");
                return;
            }

            var capture = DebugCapture!;
            var action = command.ArgByIndex(1)?.ToLowerInvariant();
            if (action is null or "" or "status" && command.ArgCount <= 2)
            {
                command.ReplyToCommand(capture.Status());
                return;
            }
            if (action == "off" && command.ArgCount == 2)
            {
                capture.Stop("manual");
                command.ReplyToCommand(capture.Status());
                return;
            }
            if (action == "on" &&
                DebugOptions.TryParse(Enumerable.Range(2, command.ArgCount - 2).Select(command.ArgByIndex).ToArray(), out var options))
            {
                var selected = options.Slot is int slot && slot < Server.MaxPlayers
                    ? DebugTrace.Actor(Utilities.GetPlayerFromSlot(slot))
                    : null;
                capture.Start(options, selected, out var status);
                command.ReplyToCommand(status);
                return;
            }
            command.ReplyToCommand("Usage: css_wcdebug status | off | on [models,abilities,functions,gameplay | all] [10-300] [slot=N] [hero=ID]");
        }

#if WC_SMOKETEST
        private void CommandSmokeTest(CCSPlayerController caller, CommandInfo commandInfo)
        {
            if (caller != null)
            {
                commandInfo.ReplyToCommand("wc_smoketest may only be executed from the server console.");
                return;
            }

            ServerSmokeTestDiagnostics.HandleCommand(this, commandInfo);
        }
#endif

        [RequiresPermissions("@css/addxp")]
        private void CommandAddXp(CCSPlayerController admin, CommandInfo commandInfo)
        {
            var xpArg = commandInfo.ArgByIndex(1);
            if (string.IsNullOrWhiteSpace(xpArg) || !int.TryParse(xpArg, out var xpToAdd) || xpToAdd <= 0)
            {
                ReplyToCaller(admin, commandInfo, "Missing or invalid positive XP amount. Correct usage: !addxp <amount> [target]");
                return;
            }

            var target = admin;

            var targetArg = commandInfo.ArgByIndex(2);
            if (!string.IsNullOrWhiteSpace(targetArg))
            {
                var resolvedTarget = GetTarget(commandInfo, 2);
                if (resolvedTarget == null) return;

                target = resolvedTarget;
            }

            if (target == null || !target.IsValid)
            {
                commandInfo.ReplyToCommand("Target player is required when running !addxp from server console.");
                return;
            }

            commandInfo.ReplyToCommand(Localizer["xp.add", xpToAdd, target.PlayerName]);
            XpSystem.AddXp(target, xpToAdd);
        }

        private static void ReplyToCaller(CCSPlayerController? player, CommandInfo commandInfo, string message)
        {
            if (player != null && player.IsValid)
            {
                player.PrintToChat(message);
                return;
            }

            commandInfo.ReplyToCommand(message);
        }

        //[RequiresPermissions("@css/setlevel")]
        //private void CommandSetLevel(CCSPlayerController admin, CommandInfo commandInfo)
        //{
        //    var levelArg = commandInfo.ArgByIndex(1);
        //    if (string.IsNullOrWhiteSpace(levelArg) || !int.TryParse(levelArg, out var level))
        //    {
        //        admin.PrintToChat("Missing level. Correct usage: !setlevel <level> [target]");
        //        return;
        //    }

        //    var target = admin;

        //    var targetArg = commandInfo.ArgByIndex(2);
        //    if (!string.IsNullOrWhiteSpace(targetArg))
        //    {
        //        var resolvedTarget = GetTarget(commandInfo, 2);
        //        if (resolvedTarget == null) return;

        //        target = resolvedTarget;
        //    }

        //    TODO set level
        //}

        private static CCSPlayerController GetTarget(CommandInfo command, int argIndex)
        {
            var matches = command.GetArgTargetResult(argIndex).ToList();
            var arg = command.GetArg(argIndex);

            switch (matches.Count)
            {
                case 0:
                    command.ReplyToCommand($"Target \"{arg}\" not found.");
                    return null;

                case 1:
                    return matches[0];

                default:
                    command.ReplyToCommand($"Multiple targets found for \"{arg}\".");
                    return null;
            }
        }

        private void CommandHelp(CCSPlayerController player, CommandInfo commandinfo)
        {
            ReplyToCaller(player, commandinfo, $" {Localizer["command.help.description"]}");
        }

        private void CommandPlayerInfo(CCSPlayerController player, CommandInfo commandInfo)
        {
            var target = player;
            var targetArg = commandInfo.ArgByIndex(1);
            if (!string.IsNullOrWhiteSpace(targetArg))
            {
                var resolved = GetTarget(commandInfo, 1);
                if (resolved == null)
                {
                    ReplyToCaller(player, commandInfo, $" {Localizer["command.info.target_not_found"]}");
                    return;
                }
                target = resolved;
            }

            if (target == null || !target.IsValid)
            {
                commandInfo.ReplyToCommand("Usage: info <player>");
                return;
            }

            foreach (var line in BuildPlayerInfoLines(player, target))
            {
                ReplyToCaller(player, commandInfo, line);
            }
        }

        private IEnumerable<string> BuildPlayerInfoLines(CCSPlayerController requester, CCSPlayerController target)
        {
            var wcPlayer = GetWcPlayer(target);
            if (wcPlayer == null)
            {
                yield return $" {Localizer["command.info.unavailable"]}";
                yield break;
            }

            var warcraftClass = wcPlayer.GetClass();
            var level = wcPlayer.GetLevel();
            var xpGoal = wcPlayer.amountToLevel == 0 ? wcPlayer.currentXp : wcPlayer.amountToLevel;
            var xpRemaining = wcPlayer.amountToLevel > 0 ? Math.Max(0, wcPlayer.amountToLevel - wcPlayer.currentXp) : 0;

            yield return $" {ChatColors.Gold}{Localizer["command.info.header", target.GetRealPlayerName()]}";
            yield return $" {ChatColors.Blue}{Localizer["command.info.race"]}{ChatColors.Default}: {warcraftClass.LocalizedDisplayName}";
            yield return $" {ChatColors.Blue}{Localizer["command.info.level.title"]}{ChatColors.Default}: {Localizer["command.info.level", level, MaxLevel, wcPlayer.currentXp, xpGoal, xpRemaining]}";

            yield return $" {ChatColors.Blue}{Localizer["command.info.abilities"]}{ChatColors.Default}:";
            for (int i = 0; i < warcraftClass.Abilities.Count; i++)
            {
                var ability = warcraftClass.GetAbility(i);
                var abilityLevel = wcPlayer.GetAbilityLevel(i);
                var maxAbilityLevel = WarcraftPlayer.GetMaxAbilityLevel(i);
                yield return $"   {ability.DisplayName}: {abilityLevel}/{maxAbilityLevel}";
            }

            foreach (var buffLine in BuildBuffLines(target))
            {
                yield return buffLine;
            }
        }

        private IEnumerable<string> BuildBuffLines(CCSPlayerController target)
        {
            var pawn = target.PlayerPawn?.Value;
            var speed = pawn?.VelocityModifier ?? 1f;
            var gravity = pawn?.GravityScale ?? 1f;
            var damageReduction = 0.0;
            var bulwark = GetWcPlayer(target)?.Items.OfType<DeathboundBulwark>().FirstOrDefault();
            if (bulwark != null)
            {
                damageReduction = Math.Clamp(bulwark.DamageReduction, 0.0, 0.9);
            }

            var hasImmunity = pawn != null && pawn.IsValid && pawn.GunGameImmunity;

            yield return $" {ChatColors.Blue}{Localizer["command.info.buffs"]}{ChatColors.Default}:";
            yield return $"   {Localizer["command.info.buff.speed", speed * 100]}";
            yield return $"   {Localizer["command.info.buff.gravity", gravity * 100]}";
            yield return $"   {Localizer["command.info.buff.damage", damageReduction * 100]}";
            yield return $"   {Localizer["command.info.buff.immunity", hasImmunity ? Localizer["command.info.value.yes"] : Localizer["command.info.value.no"]]}";
        }

        private void CommandResetSkills(CCSPlayerController client, CommandInfo commandinfo)
        {
            if (client == null || !client.IsValid)
                return;

            var wcPlayer = GetWcPlayer(client);
            if (wcPlayer == null)
            {
                client.PrintToChat($" {ChatColors.Red}Warcraft profile is not loaded.");
                return;
            }

            var abilityCount = wcPlayer.GetClass().Abilities.Count;
            for (int i = 0; i < abilityCount; i++)
            {
                wcPlayer.SetAbilityLevel(i, 0);
            }

            MarkPlayerProgressDirty(client, "reset-skills");

            if (AbilityProgression.GetFreeSkillPoints(wcPlayer) > 0)
            {
                SkillsMenu.Show(wcPlayer);
            }
        }

        private void CommandFactoryReset(CCSPlayerController client, CommandInfo commandInfo)
        {
            if (client == null || !client.IsValid)
                return;

            var wcPlayer = GetWcPlayer(client);
            if (wcPlayer == null)
            {
                client.PrintToChat($" {ChatColors.Red}Warcraft profile is not loaded.");
                return;
            }

            wcPlayer.currentLevel = 0;
            wcPlayer.currentXp = 0;
            XpSystem.RecalculateXpForLevel(wcPlayer);
            CommandResetSkills(client, commandInfo);
            MarkPlayerProgressDirty(client, "factory-reset");

            if (client.TryGetAlivePawn(out _))
            {
                client.PlayerPawn.Value.CommitSuicide(false, false);
            }
            else
            {
                client.PrintToChat($" {ChatColors.Green}Profile reset. Respawn to continue.");
            }
        }

        internal void CleanupDisconnectedPlayer(CCSPlayerController player, int slot = -1)
        {
            PlayerCache.Invalidate();
            var isLiveController = player != null && player.IsValid;
            var liveHandle = isLiveController ? player.Handle : IntPtr.Zero;
            var effectiveSlot = slot >= 0 ? slot : (isLiveController ? player.Slot : -1);
            var liveName = isLiveController ? player.GetRealPlayerName() : string.Empty;

            var removedPlayer = RemoveWcPlayerByIdentity(effectiveSlot, liveHandle);
            var cleanupHandle = removedPlayer?.CapturedHandle ?? liveHandle;
            var steamId = removedPlayer?.CapturedSteamId ?? (isLiveController ? player.SteamID : 0);

            if (steamId > 0)
            {
                MenuApi.CloseActiveMenuBySteamId(steamId);
                CS2MenuManager.API.Menu.WasdMenuInstance.CleanupPlayerState(steamId);
                _classMenuLoads.TryRemove(steamId, out _);
            }
            else if (cleanupHandle != IntPtr.Zero)
            {
                MenuApi.CloseActiveMenuByHandle(cleanupHandle);
            }

            if (removedPlayer != null)
            {
                if (!string.IsNullOrWhiteSpace(liveName))
                    removedPlayer.CapturedName = liveName;

                if (removedPlayer.CapturedSteamId > 0 &&
                    PlayerProgressSnapshot.TryCreateFromWcPlayer(removedPlayer, liveName, out var snapshot))
                {
                    MarkPlayerProgressDirty(snapshot, "disconnect");
                    QueueDirtyPlayerFlush(snapshot.SteamId, "disconnect");
                }

                try
                {
                    removedPlayer.GetClass()?.OnPlayerDisconnected();
                }
                catch (Exception ex)
                {
                    PersistentLogger.Error(nameof(CleanupDisconnectedPlayer), "Error running class disconnect cleanup.", ex, mirrorConsole: false);
                }

                Core.CooldownManager.Clear(removedPlayer);
                WeaponInsuranceService.Clear(removedPlayer.CapturedSteamId, removedPlayer.CapturedHandle);
            }

            if (cleanupHandle != IntPtr.Zero)
            {
                EffectManager?.DestroyEffects(cleanupHandle, EffectDestroyFlags.OnDisconnect);
                DerivedPlayerStateManager.ResetPlayer(cleanupHandle);
                WarcraftInvisibilityManager.ResetPlayer(cleanupHandle);
            }

            if (isLiveController)
            {
                DerivedPlayerStateManager.ResetPlayer(player);
                WeaponInsuranceService.Clear(player);
            }
        }

        private void OnClientDisconnectHandler(int slot)
        {
            var entityPtr = NativeAPI.GetEntityFromIndex(slot + 1);
            var player = entityPtr != IntPtr.Zero ? new CCSPlayerController(entityPtr) : null;
            using var debug = DebugTrace.Begin(player);
            debug.Log(DebugCategory.Gameplay, "player.cleanup", "started", "disconnect");
            DebugCapture?.StopForSlot(slot);
            CleanupDisconnectedPlayer(player, slot);
        }

        private void StartSaveClientsTimer()
        {
            _saveClientsTimer?.Kill();
            _saveClientsTimer = null;

            if (Config.SaveIntervalSeconds <= 0)
            {
                PersistentLogger.Info(nameof(StartSaveClientsTimer), "Periodic autosave disabled (SaveIntervalSeconds <= 0).", mirrorConsole: true);
                return;
            }

            _saveClientsTimer = AddTimer(
                Config.SaveIntervalSeconds,
                () => QueueDirtyPlayerFlush("autosave"),
                TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
        }

        private void StartQueuePressureMonitor()
        {
            _queuePressureTimer?.Kill();
            _queuePressureTimer = AddTimer(15f, CheckQueuePressure, TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
        }

        private void CheckQueuePressure()
        {
            _database?.CheckQueuePressure();
        }

        private async Task FlushDirtyPlayersSafeAsync(string reason)
        {
            try
            {
                await _database.FlushDirtyPlayersAsync(reason);
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(FlushDirtyPlayersSafeAsync), $"Dirty-player flush failed for '{reason}'.", ex);
                Console.WriteLine($"[WarcraftPlugin] Error while flushing dirty players: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        internal void QueueDirtyPlayerFlush(string reason)
        {
            FireAndForget(FlushDirtyPlayersSafeAsync(reason), $"dirty-flush:{reason}");
        }

        private async Task FlushDirtyPlayerSafeAsync(long steamId, string reason)
        {
            try
            {
                await _database.FlushDirtyPlayerAsync(steamId, reason);
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(FlushDirtyPlayerSafeAsync), $"Dirty-player flush failed for steamid={steamId} ('{reason}').", ex);
                Console.WriteLine($"[WarcraftPlugin] Error while flushing player progress: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        internal void QueueDirtyPlayerFlush(long steamId, string reason)
        {
            FireAndForget(FlushDirtyPlayerSafeAsync(steamId, reason), $"dirty-player-flush:{reason}:{steamId}");
        }

        internal void MarkPlayerProgressDirty(CCSPlayerController player, string reason = "progress")
        {
            if (player == null || !player.IsValid) return;
            _database?.MarkPlayerDirty(player, reason);
        }

        internal void MarkPlayerProgressDirty(PlayerProgressSnapshot snapshot, string reason = "progress")
        {
            _database?.MarkPlayerDirty(snapshot, reason);
        }

        internal async Task FlushPlayerProgressBarrierAsync(CCSPlayerController player, string reason)
        {
            if (player == null || !player.IsValid || player.IsBot)
                return;

            var playerLabel = player.GetRealPlayerName();
            try
            {
                await _database.SavePlayerToDatabase(player);
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(FlushPlayerProgressBarrierAsync), $"Barrier flush failed for '{playerLabel}' ({reason}).", ex);
                Console.WriteLine($"[WarcraftPlugin] Error while flushing player progress barrier: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                throw;
            }
        }

        internal void FireAndForget(Task task, string operation)
        {
            if (task == null)
                return;

            _ = ObserveTaskAsync(task, operation);
        }

        private async Task ObserveTaskAsync(Task task, string operation)
        {
            try
            {
                await task;
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(FireAndForget), $"Unhandled fire-and-forget failure during '{operation}'.", ex);
                Console.WriteLine($"[WarcraftPlugin] Unhandled fire-and-forget failure during '{operation}': {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        private void FlushDirtyPlayersBarrier(string reason, TimeSpan timeout)
        {
            if (_database == null)
                return;

            try
            {
                _database.FlushAllDirtyAndDrainAsync(reason, timeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                PersistentLogger.Warn(
                    nameof(FlushDirtyPlayersBarrier),
                    $"Timed out draining dirty-player queue for '{reason}' after {timeout.TotalSeconds:F0}s. dirtyCount={_database.DirtyCount}, queueDepth={_database.PendingQueueDepth}",
                    mirrorConsole: true);
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(FlushDirtyPlayersBarrier), $"Barrier flush failed for '{reason}'.", ex, mirrorConsole: true);
                Console.WriteLine($"[WarcraftPlugin] Barrier flush failed for '{reason}': {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        private void ResetAllInMemoryProgress()
        {
            foreach (var entry in WarcraftPlayers)
            {
                var wcPlayer = entry.Value;
                if (wcPlayer == null)
                    continue;

                wcPlayer.currentLevel = 0;
                wcPlayer.currentXp = 0;
                XpSystem?.RecalculateXpForLevel(wcPlayer);
                for (int i = 0; i < 4; i++)
                {
                    wcPlayer.SetAbilityLevel(i, 0);
                }
                wcPlayer.Items?.Clear();
            }
        }

        private void OnMapEndHandler()
        {
            using var debug = DebugTrace.Begin();
            debug.Log(DebugCategory.Gameplay, "map.cleanup", "started", "map_end");
            PlayerCache.Invalidate();
            MenuApi.CloseAllMenus();
            EffectManager.DestroyAllEffects(finishEffects: true);
            Tinker.ResetDroneScheduler();
            Necromancer.CleanupAllZombies();
            Shapeshifter.CleanupAllCameras();
            AmuletOfTheCat.ResetSilentFootstepState();
            WarcraftInvisibilityManager.Reset();
            DerivedPlayerStateManager.ClearAll();
            WeaponInsuranceService.Reset();
            BotUltimateController?.Reset();
            _eventSystem?.OnMapChange();
            DebugCapture?.Stop("map_end");
            if (Config.MatchReset)
            {
                ResetAllInMemoryProgress();
                _database.ResetClients();
            }
            else
            {
                FlushDirtyPlayersBarrier("map-end", TimeSpan.FromSeconds(3));
            }
        }

        private void OnMapStartHandler(string mapName)
        {
            PlayerCache.Invalidate();
            _database?.ResetQueuePressureMonitor();
            BotUltimateController?.Reset();
            _eventSystem?.OnMapChange();
            if (Config.MatchReset)
            {
                ResetAllInMemoryProgress();
                _database.ResetClients();
            }
            StartSaveClientsTimer();
            StartQueuePressureMonitor();
            WeaponInsuranceService.Reset();
        }

        private void OnClientPutInServerHandler(int slot)
        {
            PlayerCache.Invalidate();
            var entityPtr = NativeAPI.GetEntityFromIndex(slot + 1);
            if (entityPtr == IntPtr.Zero)
                return;

            var player = new CCSPlayerController(entityPtr);
            Console.WriteLine($"Put in server {player.Handle}");
            if (!player.IsValid)
                return;

            if (player.IsBot)
            {
                var botWcPlayer = CreateBotPlayer(player);
                SetWcPlayer(player, botWcPlayer);
                return;
            }

            var expectedHandle = player.Handle;
            var steamId = (long)player.SteamID;
            var playerName = player.GetRealPlayerName();
            if (steamId <= 0)
                return;

            FireAndForget(OnClientPutInServerAsync(slot, player, expectedHandle, steamId, playerName), $"client-put-in-server:{slot}");
        }

        private async Task OnClientPutInServerAsync(int slot, CCSPlayerController player, IntPtr expectedHandle, long steamId, string playerName)
        {
            try
            {
                var profile = await _database.LoadPlayerProfileAsync(steamId, playerName, XpSystem, notifyDisabledClass: true);
                if (profile == null)
                    return;

                Server.NextFrame(() =>
                {
                    if (player == null || !player.IsValid || player.Handle != expectedHandle || (long)player.SteamID != steamId)
                        return;

                    var wcPlayer = new WarcraftPlayer(player);
                    wcPlayer.LoadClassInformation(profile.RaceInformation, XpSystem);
                    SetWcPlayer(player, wcPlayer);

                    if (profile.WasFallbackRace)
                    {
                        player.PrintToChat(" " + Localizer["class.disabled", profile.FallbackDisplayName]);
                    }

                    Console.WriteLine("Player just connected: " + wcPlayer);
                });
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(OnClientPutInServerHandler), $"Player initialization failed for slot {slot}.", ex);
                Console.WriteLine($"[WarcraftPlugin] Error in OnClientPutInServerHandler: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        internal async Task<WarcraftPlayer> ChangeClass(CCSPlayerController player, string classInternalName, bool applyPreservedItems = true)
        {
            if (player == null || !player.IsValid)
                return null;

            var warcraftPlayer = GetWcPlayer(player);
            if (warcraftPlayer == null || string.IsNullOrWhiteSpace(classInternalName))
                return warcraftPlayer;

            var expectedHandle = player.Handle;
            if (!_classChangesInFlight.TryAdd(expectedHandle, 0))
                return warcraftPlayer;

            var playerSteamId = (long)player.SteamID;
            var playerLabel = player.GetRealPlayerName();
            if (string.IsNullOrWhiteSpace(playerLabel))
                playerLabel = $"steamid:{playerSteamId}";

            var oldClassName = warcraftPlayer.className;
            DebugTrace.Operation classOperation;
            using (var debug = DebugTrace.Begin(player))
            {
                debug.Log(DebugCategory.Gameplay, "class.change", "requested", "class_transition");
                classOperation = debug.Operation;
            }
            try
            {
                var targetClass = classManager.GetAllClasses()
                    .FirstOrDefault(x => x.InternalName.Equals(classInternalName, StringComparison.OrdinalIgnoreCase));

                if (targetClass == null)
                {
                    player.PrintToChat($" Unable to switch class, '{classInternalName}' is not available.");
                    return warcraftPlayer;
                }

                if (warcraftPlayer.className.Equals(targetClass.InternalName, StringComparison.OrdinalIgnoreCase))
                {
                    warcraftPlayer.ClearQueuedClassChange();
                    return warcraftPlayer;
                }

                var preservedItems = warcraftPlayer.Items?.Select(item => item.Clone()).ToList();
                PlayerProgressSnapshot oldSnapshot = default;
                var hasOldSnapshot = !player.IsBot && PlayerProgressSnapshot.TryCreate(player, out oldSnapshot);

                // 1. Save old class progress (Async, DB thread using pre-captured main-thread snapshot)
                if (hasOldSnapshot)
                {
                    await _database.SaveSnapshotBarrierAsync(oldSnapshot);
                }

                // 2. Perform game state mutations on Main Thread
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Server.NextFrame(() =>
                {
                    try
                    {
                        using var debug = DebugTrace.Resume(classOperation);
                        if (!player.IsValid || player.Handle != expectedHandle)
                        {
                            debug.Log(DebugCategory.Gameplay, "class.change", "rejected", "connection_changed");
                            tcs.SetResult(false);
                            return;
                        }

                        DerivedPlayerStateManager.ResetPlayer(player);
                        EffectManager?.DestroyEffects(player, EffectDestroyFlags.OnChangingRace);
                        warcraftPlayer.GetClass()?.ResetCooldowns();
                        warcraftPlayer.GetClass()?.PlayerChangingToAnotherRace();
                        tcs.SetResult(true);
                    }
                    catch (Exception ex)
                    {
                        tcs.SetException(ex);
                    }
                });

                if (!await tcs.Task)
                    return warcraftPlayer;

                // 4. Save new class to DB (Async, DB thread)
                await _database.SaveCurrentClass(playerSteamId, playerLabel, targetClass.InternalName);

                // 5. Load new class stats (Async, DB thread -> plain POCO)
                var loadedProfile = await _database.LoadPlayerProfileAsync(playerSteamId, playerLabel, XpSystem, notifyDisabledClass: false);

                if (loadedProfile == null)
                {
                    Console.WriteLine($"[Warcraft] Failed to reload player after class change. Reverting.");
                    await _database.SaveCurrentClass(playerSteamId, playerLabel, oldClassName);

                    Server.NextFrame(() =>
                    {
                        warcraftPlayer.ClearQueuedClassChange();
                        if (player.IsValid && player.Handle == expectedHandle)
                            player.PrintToChat($" {ChatColors.Red}Error changing class. Please try again.");
                    });
                    return warcraftPlayer;
                }

                var applyTcs = new TaskCompletionSource<WarcraftPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
                Server.NextFrame(() =>
                {
                    try
                    {
                        using var debug = DebugTrace.Resume(classOperation);
                        if (!player.IsValid || player.Handle != expectedHandle || (long)player.SteamID != playerSteamId)
                        {
                            debug.Log(DebugCategory.Gameplay, "class.change", "rejected", "connection_changed");
                            applyTcs.SetResult(null);
                            return;
                        }

                        var refreshedPlayer = new WarcraftPlayer(player);
                        refreshedPlayer.LoadClassInformation(loadedProfile.RaceInformation, XpSystem);
                        refreshedPlayer.ClearQueuedClassChange();
                        SetWcPlayer(player, refreshedPlayer);

                        if (preservedItems?.Count > 0)
                        {
                            foreach (var storedItem in preservedItems)
                            {
                                if (refreshedPlayer.AddItem(storedItem) && applyPreservedItems && player.PawnIsAlive)
                                {
                                    storedItem.Apply(player);
                                }
                            }
                        }

                        AbilityBenefitAnnouncer.SendRoundSummary(player, refreshedPlayer);
                        debug.Log(DebugCategory.Gameplay, "class.change", "applied", "class_installed");
                        applyTcs.SetResult(refreshedPlayer);
                    }
                    catch (Exception ex)
                    {
                        applyTcs.SetException(ex);
                    }
                });
                var appliedPlayer = await applyTcs.Task;
                return appliedPlayer ?? warcraftPlayer;
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(nameof(ChangeClass), $"ChangeClass failed for '{playerLabel}' -> '{classInternalName}'.", ex);
                Console.WriteLine($"[WarcraftPlugin] Error in ChangeClass: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                Server.NextFrame(() =>
                {
                    using var debug = DebugTrace.Resume(classOperation);
                    debug.Log(DebugCategory.Gameplay, "class.change", "failed", "transition_exception");
                    warcraftPlayer.ClearQueuedClassChange();
                    if (player.IsValid && player.Handle == expectedHandle)
                        player.PrintToChat($" {ChatColors.Red}An error occurred while changing class.");
                });

                try
                {
                    await _database.SaveCurrentClass(playerSteamId, playerLabel, oldClassName);
                }
                catch (Exception revertEx)
                {
                    PersistentLogger.Error(nameof(ChangeClass), $"Failed to revert class change for '{playerLabel}' back to '{oldClassName}'.", revertEx);
                    Console.WriteLine($"[WarcraftPlugin] Failed to revert class change: {revertEx.Message}");
                    Console.WriteLine(revertEx.StackTrace);
                }
                return warcraftPlayer;
            }
            finally
            {
                _classChangesInFlight.TryRemove(expectedHandle, out _);
            }
        }

        private void UltimatePressed(CCSPlayerController client, CommandInfo commandinfo) => TriggerUltimate(client);

        internal void TriggerUltimate(CCSPlayerController client)
        {
            if (client == null || !client.IsValid)
                return;

            var resolution = BotControl.ResolveUltimateController(client);
            if (!resolution.Success)
            {
                using var debug = DebugTrace.Begin(client);
                debug.Log(DebugCategory.Abilities, "ultimate", "rejected", "bot_control_unavailable", new(Ability: 3));
                client.PrintToCenter(" Warcraft bot control is not ready yet.");
                client.PlayLocalSound("sounds/common/talk.vsnd");
                PersistentLogger.Error(
                    nameof(UltimatePressed),
                    $"Ultimate bot-control resolution failed. reason={resolution.FailureReason}, client='{client.GetRealPlayerName()}', clientHandle={client.Handle}, controllingBot={client.ControllingBot}, originalControllerValid={client.OriginalControllerOfCurrentPawn?.Value?.IsValid}");
                return;
            }

            var abilityController = resolution.Controller;
            using var cast = DebugTrace.Begin(abilityController);
            cast.Log(DebugCategory.Abilities, "ultimate", "requested", "player_command", new(Ability: 3));

            // CRITICAL FIX: Prevent dead players from using ultimate abilities
            if (!abilityController.IsAlive())
            {
                cast.Log(DebugCategory.Abilities, "ultimate", "rejected", "not_alive", new(Ability: 3));
                client.PrintToCenter(" You must be alive to use your ultimate!");
                client.PlayLocalSound("sounds/common/talk.vsnd");
                return;
            }

            var warcraftPlayer = abilityController.IsBot
                ? GetOrCreateBotWcPlayer(abilityController)
                : abilityController.GetWarcraftPlayer();

            var warcraftClass = warcraftPlayer?.GetClass();
            if (warcraftPlayer == null || warcraftClass == null)
            {
                cast.Log(DebugCategory.Abilities, "ultimate", "rejected", "profile_unavailable", new(Ability: 3));
                client.PrintToCenter(" Warcraft data is not ready yet.");
                client.PlayLocalSound("sounds/common/talk.vsnd");
                PersistentLogger.Error(
                    nameof(UltimatePressed),
                    $"Ultimate requested without Warcraft data. client='{client.GetRealPlayerName()}', controllingBot={client.ControllingBot}, abilityControllerHandle={abilityController.Handle}");
                return;
            }

            if (warcraftPlayer.GetAbilityLevel(3) < 1)
            {
                cast.Log(DebugCategory.Abilities, "ultimate", "rejected", "not_learned", new(Ability: 3));
                client.PrintToCenter(" " + Localizer["no.ultimate"]);
                client.PlayLocalSound("sounds/common/talk.vsnd");
            }
            else if (!warcraftClass.IsAbilityReady(3))
            {
                cast.Log(DebugCategory.Abilities, "ultimate", "rejected", "on_cooldown", new(Ability: 3));
                client.PrintToCenter(" " + Localizer["ultimate.countdown", Math.Ceiling(warcraftClass.AbilityCooldownRemaining(3))]);
                client.PlayLocalSound("sounds/common/talk.vsnd");
            }
            else
            {
                try
                {
                    warcraftClass.InvokeAbility(3);
                }
                catch (Exception ex)
                {
                    PersistentLogger.Error(
                        nameof(UltimatePressed),
                        $"Ultimate failed. client='{client.GetRealPlayerName()}', abilityOwner='{abilityController.GetRealPlayerName()}', class='{warcraftClass.InternalName}', controllingBot={client.ControllingBot}.",
                        ex,
                        mirrorConsole: true);
                    client.PrintToCenter(" Ultimate failed. Check server logs.");
                    client.PlayLocalSound("sounds/common/talk.vsnd");
                }
            }
        }

        public void OnConfigParsed(Config config)
        {
            MenuPreferenceResolver.NormalizeConfig(config);
            Config = config;
            Shop.Items.ApplyOverrides(config);
        }

        public override void Unload(bool hotReload)
        {
            DebugCapture?.Stop("unload");
            PersistentLogger.Info(nameof(WarcraftPlugin), $"Unloading {ModuleName} v{ModuleVersion} (hotReload={hotReload}).", mirrorConsole: true);
            foreach (var player in Utilities.GetPlayers())
            {
                //Avoid getting stuck in old menu
                player.EnableMovement();
            }
            _eventSystem?.Dispose();
            MenuApi.CloseAllMenus();
            CS2MenuManager.API.Menu.WasdMenuStateManager.UnregisterEvents();
            EffectManager?.Dispose();
            PerformanceDiagnostics?.Dispose();
            Tinker.ResetDroneScheduler();
            Necromancer.CleanupAllZombies();
            Shapeshifter.CleanupAllCameras();
            AmuletOfTheCat.ResetSilentFootstepState();
            WarcraftInvisibilityManager.Reset();
            DerivedPlayerStateManager.ClearAll();
            WeaponInsuranceService.Reset();
            PlayerCache.Invalidate();
            CooldownManager?.Dispose();
            BotUltimateController?.Dispose();
            AdvertManager?.Cancel();
            _saveClientsTimer?.Kill();
            _queuePressureTimer?.Kill();
            classManager?.Dispose();
            FlushDirtyPlayersBarrier("unload", TimeSpan.FromSeconds(3));
            _database?.Dispose();
            VolumeFix.Unload();
            PersistentLogger.Shutdown();
            if (ReferenceEquals(_instance, this))
            {
                _instance = null;
            }
            base.Unload(hotReload);
        }
    }
}
