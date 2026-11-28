using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using CS2MenuManager.API.Interface;
using CS2MenuManager.API.Menu;

namespace CS2MenuManager.API.Class;

/// <summary>
/// Manages the active menus for players.
/// </summary>
public static class MenuManager
{
    private static readonly Dictionary<ulong, (IMenuInstance Instance, Timer? Timer)> ActiveMenus = [];
    private static readonly MenuSessionTracker Sessions = new();

    /// <summary>
    /// A static readonly dictionary that maps menu type names to their corresponding <see cref="Type"/> objects.
    /// </summary>
    public static readonly Dictionary<string, Type> MenuTypesList = new()
    {
        { "ConsoleMenu", typeof(ConsoleMenu) },
        { "ChatMenu", typeof(ChatMenu) },
        { "WasdMenu", typeof(WasdMenu) },
        { "CenterHtmlMenu", typeof(CenterHtmlMenu) }
    };

    internal static ulong ResolveSessionKey(bool isValid, ulong steamId, nint handle)
    {
        if (!isValid)
            return 0;

        return steamId != 0 ? steamId : unchecked((ulong)handle.ToInt64());
    }

    internal static ulong GetSessionKey(CCSPlayerController? player)
    {
        if (player == null || !player.IsValid)
            return 0;

        return ResolveSessionKey(true, player.SteamID, player.Handle);
    }

    /// <summary>
    /// Gets the active menu for the specified player.
    /// </summary>
    /// <param name="player">The player controller.</param>
    /// <returns>The active menu instance, or null if no menu is active.</returns>
    public static IMenuInstance? GetActiveMenu(CCSPlayerController? player)
    {
        ulong sessionKey = GetSessionKey(player);
        if (sessionKey == 0)
            return null;

        return ActiveMenus.TryGetValue(sessionKey, out (IMenuInstance Instance, Timer? Timer) value) ? value.Instance : null;
    }

    /// <summary>
    /// Closes the active menu for the specified player.
    /// </summary>
    /// <param name="player">The player controller.</param>
    public static void CloseActiveMenu(CCSPlayerController player)
    {
        CloseActiveMenu(player, expectedInstance: null, invalidatePendingOpen: true);
    }

    public static void CloseActiveMenuBySteamId(ulong steamId, bool exitSound = false)
    {
        if (steamId == 0)
            return;

        Sessions.Cancel(steamId);
        if (!ActiveMenus.TryGetValue(steamId, out (IMenuInstance Instance, Timer? Timer) value))
            return;

        ActiveMenus.Remove(steamId);
        value.Timer?.Kill();
        value.Instance.Close(exitSound);
    }

    internal static void CloseActiveMenuByHandle(nint handle, bool exitSound = false)
    {
        if (handle == nint.Zero)
            return;

        CloseActiveMenuBySteamId(unchecked((ulong)handle.ToInt64()), exitSound);
    }

    internal static void CleanupPlayerSession(ulong sessionKey)
    {
        if (sessionKey == 0)
            return;

        CloseActiveMenuBySteamId(sessionKey);
        Sessions.Remove(sessionKey);
    }

    private static void CloseActiveMenu(CCSPlayerController player, IMenuInstance? expectedInstance, bool invalidatePendingOpen)
    {
        if (player == null)
            return;

        ulong sessionKey = player.IsValid
            ? GetSessionKey(player)
            : (expectedInstance as BaseMenuInstance)?.CapturedSessionKey ?? 0;

        if (sessionKey == 0)
            return;

        if (!ActiveMenus.TryGetValue(sessionKey, out (IMenuInstance Instance, Timer? Timer) value))
        {
            if (expectedInstance == null && invalidatePendingOpen)
                Sessions.Cancel(sessionKey);
            return;
        }

        if (expectedInstance != null && !ReferenceEquals(value.Instance, expectedInstance))
            return;

        if (invalidatePendingOpen)
            Sessions.Cancel(sessionKey);

        ActiveMenus.Remove(sessionKey);
        value.Timer?.Kill();
        value.Instance.Close(true);
    }

    internal static void DisposeActiveMenu(ulong sessionKey, IMenuInstance instance)
    {
        if (sessionKey == 0 || !ActiveMenus.TryGetValue(sessionKey, out (IMenuInstance Instance, Timer? Timer) value))
            return;

        if (!ReferenceEquals(value.Instance, instance))
            return;

        value.Timer?.Kill();
        ActiveMenus.Remove(sessionKey);
    }

    public static void CloseAllMenus()
    {
        Sessions.CancelAll();

        var sessionKeys = new List<ulong>(ActiveMenus.Keys);
        foreach (ulong sessionKey in sessionKeys)
            CloseActiveMenuBySteamId(sessionKey, exitSound: true);

        ActiveMenus.Clear();
    }

    /// <summary>
    /// Opens a menu for the specified player.
    /// </summary>
    /// <typeparam name="TMenu">The type of the menu.</typeparam>
    /// <param name="player">The player controller.</param>
    /// <param name="menu">The menu to open.</param>
    /// <param name="firstItem">The index of the first item to display.</param>
    /// <param name="createInstance">The function to create a menu instance.</param>
    public static void OpenMenu<TMenu>(CCSPlayerController player, TMenu menu, int? firstItem, Func<CCSPlayerController, TMenu, IMenuInstance> createInstance)
        where TMenu : IMenu
    {
        if (player == null || !player.IsValid)
            return;

        if (menu.ItemOptions.Count == 0)
        {
            if (!player.IsBot)
                player.PrintToChat(player.Localizer("OptionListEmpty"));
            return;
        }

        ulong sessionKey = GetSessionKey(player);
        nint expectedHandle = player.Handle;
        CloseActiveMenu(player, expectedInstance: null, invalidatePendingOpen: false);
        var sessionGeneration = Sessions.Begin(sessionKey);

        Server.NextFrame(() =>
        {
            if (!player.IsValid || player.Handle != expectedHandle || GetSessionKey(player) != sessionKey || !Sessions.IsCurrent(sessionKey, sessionGeneration))
                return;

            IMenuInstance instance = createInstance.Invoke(player, menu);

            if (instance is BaseMenuInstance baseMenuInstance)
            {
                baseMenuInstance.RegisterOnKeyPress();
                baseMenuInstance.RegisterPlayerDisconnectEvent();

                if (firstItem.HasValue)
                {
                    baseMenuInstance.SeekToItem(Math.Clamp(firstItem.Value, 0, menu.ItemOptions.Count - 1));
                }
            }

            CounterStrikeSharp.API.Modules.Timers.Timer? timer = null;
            if (menu.MenuTime > 0)
                timer = menu.Plugin.AddTimer(menu.MenuTime, () => CloseActiveMenu(player, instance, invalidatePendingOpen: true), TimerFlags.STOP_ON_MAPCHANGE);

            ActiveMenus[sessionKey] = (instance, timer);

            instance.Display();
        });
    }

    /// <summary>
    /// Handles key press events for the active menu of the specified player.
    /// </summary>
    /// <param name="player">The player controller.</param>
    /// <param name="key">The key that was pressed.</param>
    public static void OnKeyPress(CCSPlayerController player, int key)
    {
        GetActiveMenu(player)?.OnKeyPress(player, key);
    }

    /// <summary>
    /// Creates a menu instance of a specified type
    /// </summary>
    /// <typeparam name="T">Type of menu to create (must implement BaseMenu)</typeparam>
    /// <param name="title">The title of the menu.</param>
    /// <param name="plugin">The plugin associated with the menu.</param>
    /// <returns>New menu instance of a requested type</returns>
    public static T CreateMenu<T>(string title, BasePlugin plugin) where T : BaseMenu
    {
        return (T)MenuByType(typeof(T), title, plugin);
    }

    /// <summary>
    /// Creates a menu instance based on Type parameter
    /// </summary>
    /// <param name="menuType">Type of menu to create</param>
    /// <param name="title">The title of the menu.</param>
    /// <param name="plugin">The plugin associated with the menu.</param>
    /// <returns>New menu instance of a requested type</returns>
    public static BaseMenu MenuByType(Type menuType, string title, BasePlugin plugin)
    {
        return menuType switch
        {
            { } t when t == typeof(PlayerMenu) => new PlayerMenu(title, plugin),
            { } t when t == typeof(ChatMenu) => new ChatMenu(title, plugin),
            { } t when t == typeof(ConsoleMenu) => new ConsoleMenu(title, plugin),
            { } t when t == typeof(CenterHtmlMenu) => new CenterHtmlMenu(title, plugin),
            { } t when t == typeof(WasdMenu) => new WasdMenu(title, plugin),
            _ => throw new ArgumentException($"Unsupported menu type: {menuType.FullName}", nameof(menuType))
        };
    }

    /// <summary>
    /// Creates a menu instance based on (string)Type parameter.
    /// </summary>
    /// <param name="menuType">Type of menu to create</param>
    /// <param name="title">The title of the menu.</param>
    /// <param name="plugin">The plugin associated with the menu.</param>
    /// <returns>New menu instance of a requested type</returns>
    public static BaseMenu MenuByType(string menuType, string title, BasePlugin plugin)
    {
        return menuType switch
        {
            "PlayerMenu" => new PlayerMenu(title, plugin),
            "ChatMenu" => new ChatMenu(title, plugin),
            "ConsoleMenu" => new ConsoleMenu(title, plugin),
            "CenterHtmlMenu" => new CenterHtmlMenu(title, plugin),
            "WasdMenu" => new WasdMenu(title, plugin),
            _ => throw new ArgumentException($"Unsupported menu type", nameof(menuType))
        };
    }

    /// <summary>
    /// Reloads config variables
    /// </summary>
    public static void ReloadConfig()
    {
        ConfigManager.LoadConfig();
    }
}
