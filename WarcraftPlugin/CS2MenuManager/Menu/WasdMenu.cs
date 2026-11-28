using System.Text;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Events;
using CS2MenuManager.API.Class;
using CS2MenuManager.API.Enum;
using CS2MenuManager.API.Interface;
using static CounterStrikeSharp.API.Core.Listeners;
using static CS2MenuManager.API.Class.Buttons;
using static CS2MenuManager.API.Class.ConfigManager;

namespace CS2MenuManager.API.Menu;

/// <summary>
/// Represents a WASD menu with customizable colors and options.
/// </summary>
/// <param name="title">The title of the menu.</param>
/// <param name="plugin">The plugin associated with the menu.</param>
public class WasdMenu(string title, BasePlugin plugin) : BaseMenu(title, plugin)
{
    /// <summary>
    /// Displays the menu to the specified player for a specified duration.
    /// </summary>
    /// <param name="player">The player to whom the menu is displayed.</param>
    /// <param name="time">The duration for which the menu is displayed.</param>
    public override void Display(CCSPlayerController player, int time)
    {
        MenuTime = time;
        MenuManager.OpenMenu(player, this, null, (p, m) => new WasdMenuInstance(p, m));
    }

    /// <summary>
    /// Displays the menu to the specified player for a specified duration, starting from the given item.
    /// </summary>
    /// <param name="player">The player to whom the menu is displayed.</param>
    /// <param name="firstItem">The index of the first item to display.</param>
    /// <param name="time">The duration for which the menu is displayed.</param>
    public override void DisplayAt(CCSPlayerController player, int firstItem, int time)
    {
        MenuTime = time;
        MenuManager.OpenMenu(player, this, firstItem, (p, m) => new WasdMenuInstance(p, m));
    }
}

/// <summary>
/// Represents an instance of a WASD menu with player-specific data.
/// </summary>
public class WasdMenuInstance : BaseMenuInstance
{
    private readonly List<(PlayerButtons Button, Action Action)> _boundButtons = [];

    /// <summary>
    /// Gets the number of items displayed per page.
    /// </summary>
    public override int NumPerPage => 5;

    protected override int ResolveChoiceIndexForItem(int absoluteItemIndex) => absoluteItemIndex;

    /// <summary>
    /// Gets or sets the display string for the menu.
    /// </summary>
    public string DisplayString = "";

    private PlayerButtons OldButton;
    private readonly float OldVelocityModifier = 1.0f;

    /// <summary>
    /// Initializes a new instance of the <see cref="WasdMenuInstance"/> class.
    /// </summary>
    /// <param name="player">The player associated with this menu instance.</param>
    /// <param name="menu">The menu associated with this instance.</param>
    public WasdMenuInstance(CCSPlayerController player, IMenu menu) : base(player, menu)
    {
        if (Menu is not WasdMenu wasdMenu)
            return;

        Menu.Plugin.RegisterListener<OnTick>(OnTick);

        AddButtonBinding(wasdMenu.WasdMenu_ScrollUpKey, ScrollUp);
        AddButtonBinding(wasdMenu.WasdMenu_ScrollDownKey, ScrollDown);
        AddButtonBinding(wasdMenu.WasdMenu_SelectKey, Choose);
        AddButtonBinding(wasdMenu.WasdMenu_PrevKey, PrevSubMenu);
        AddButtonBinding(wasdMenu.WasdMenu_ExitKey, () => { if (Menu.ExitButton) Close(true); });

        Player.SaveSpeed(ref OldVelocityModifier);
        RestoreMenuState();
    }

    private void AddButtonBinding(string? keyName, Action action)
    {
        if (!string.IsNullOrWhiteSpace(keyName) && ButtonMapping.TryGetValue(keyName, out PlayerButtons mappedBtn))
            _boundButtons.Add((mappedBtn, action));
    }

    /// <summary>
    /// Displays the menu to the player.
    /// </summary>
    public override void Display()
    {
        if (Menu is not WasdMenu wasdMenu) return;

        string leftArrow = $"<font color='{wasdMenu.WasdMenu_ArrowColor}'>▶ [</font>";
        string rightArrow = $"<font color='{wasdMenu.WasdMenu_ArrowColor}'> ] ◀</font>";

        StringBuilder builder = new();
        int totalPages = (int)Math.Ceiling((double)Menu.ItemOptions.Count / MenuItemsPerPage);
        int currentPage = Page + 1;
        builder.Append($"<font color='{wasdMenu.WasdMenu_TitleColor}'>{Menu.Title}</font> ({currentPage}/{totalPages})<br>");

        int maxIndex = Math.Min(CurrentOffset + MenuItemsPerPage, Menu.ItemOptions.Count);
        for (int i = CurrentOffset; i < maxIndex; i++)
        {
            ItemOption option = Menu.ItemOptions[i];
            if (i == CurrentChoiceIndex)
            {
                builder.AppendLine(option.DisableOption switch
                {
                    DisableOption.None =>
                        $"{leftArrow} <font color='{wasdMenu.WasdMenu_SelectedOptionColor}'>{option.Text}</font> {rightArrow}<br>",
                    DisableOption.DisableShowNumber or DisableOption.DisableHideNumber =>
                        $"{leftArrow} <font color='{wasdMenu.WasdMenu_DisabledOptionColor}'>{option.Text}</font> {rightArrow}<br>",
                    _ => string.Empty
                });
            }
            else
            {
                builder.AppendLine(option.DisableOption switch
                {
                    DisableOption.None =>
                        $"<font color='{wasdMenu.WasdMenu_OptionColor}'>{option.Text}</font><br>",
                    DisableOption.DisableShowNumber or DisableOption.DisableHideNumber =>
                        $"<font color='{wasdMenu.WasdMenu_DisabledOptionColor}'>{option.Text}</font><br>",
                    _ => string.Empty
                });
            }
        }

        List<string> buttomText =
        [
            $"<font class='fontSize-s' color='{wasdMenu.WasdMenu_ScrollUpDownKeyColor}'>{Player.Localizer("ScrollKey", wasdMenu.WasdMenu_ScrollUpKey, wasdMenu.WasdMenu_ScrollDownKey)}</font>",
            $"<font class='fontSize-s' color='{wasdMenu.WasdMenu_SelectKeyColor}'>{Player.Localizer("SelectKey", wasdMenu.WasdMenu_SelectKey)}</font>"
        ];

        if (wasdMenu.PrevMenu != null)
            buttomText.Add($"<font class='fontSize-s' color='{wasdMenu.WasdMenu_PrevKeyColor}'>{Player.Localizer("PrevKey", wasdMenu.WasdMenu_PrevKey)}</font>");

        if (HasExitButton)
            buttomText.Add($"<font class='fontSize-s' color='{wasdMenu.WasdMenu_ExitKeyColor}'>{Player.Localizer("ExitKey", wasdMenu.WasdMenu_ExitKey)}</font>");

        builder.AppendLine(string.Join(" | ", buttomText));

        DisplayString = builder.ToString();
    }

    /// <summary>
    /// Closes the menu.
    /// </summary>
    public override void Close(bool exitSound)
    {
        if (IsDisposed)
            return;

        SaveMenuState();
        DisplayString = string.Empty;
        base.Close(exitSound);
        Menu.Plugin.RemoveListener<OnTick>(OnTick);

        if (Player != null && Player.IsValid)
        {
            if (!Player.IsBot)
                Player.PrintToCenterHtml(" ");

            if (((WasdMenu)Menu).WasdMenu_FreezePlayer)
                Player.Unfreeze(OldVelocityModifier);

            if (!Player.IsBot && exitSound && !string.IsNullOrEmpty(Config.Sound.Exit))
                Player.ExecuteClientCommand($"play {Config.Sound.Exit}");
        }
    }

    /// <summary>
    /// Handles the tick event for the menu.
    /// </summary>
    public void OnTick()
    {
        if (IsDisposed || Player == null || !Player.IsValid)
        {
            Close(false);
            return;
        }

        PlayerButtons button = Player.Buttons;

        for (int i = 0; i < _boundButtons.Count; i++)
        {
            var (mappedBtn, action) = _boundButtons[i];
            if ((button & mappedBtn) != 0 || (OldButton & mappedBtn) == 0)
                continue;

            action.Invoke();
            break;
        }

        if (IsDisposed || !Player.IsValid)
            return;

        OldButton = button;

        if (!string.IsNullOrEmpty(DisplayString) && !Player.IsBot)
            Player.PrintToCenterHtml(DisplayString);

        if (((WasdMenu)Menu).WasdMenu_FreezePlayer)
            Player.Freeze();
    }

    /// <summary>
    /// Chooses the currently selected option.
    /// </summary>
    public void Choose()
    {
        if (CurrentChoiceIndex < 0 || CurrentChoiceIndex >= Menu.ItemOptions.Count)
            return;

        ItemOption option = Menu.ItemOptions[CurrentChoiceIndex];

        if (option.DisableOption != DisableOption.None)
        {
            if (!Player.IsBot)
                Player.PrintToChat(Player.Localizer("WarnDisabledItem"));
            return;
        }

        if (!Player.IsBot && !string.IsNullOrEmpty(Config.Sound.Select))
            Player.ExecuteClientCommand($"play {Config.Sound.Select}");

        SaveMenuState();
        HandleSelectAction(option);
    }

    /// <summary>
    /// Scrolls down to the next option.
    /// </summary>
    public void ScrollDown()
    {
        int start = CurrentChoiceIndex;
        if (start == Menu.ItemOptions.Count - 1) return;

        CurrentChoiceIndex = (CurrentChoiceIndex + 1) % Menu.ItemOptions.Count;
        if (CurrentChoiceIndex == start) return;

        if (CurrentChoiceIndex >= CurrentOffset + NumPerPage)
            NextPage();
        else
            Display();

        if (!Player.IsBot && !string.IsNullOrEmpty(Config.Sound.ScrollDown))
            Player.ExecuteClientCommand($"play {Config.Sound.ScrollDown}");
    }

    /// <summary>
    /// Scrolls up to the previous option.
    /// </summary>
    public void ScrollUp()
    {
        int start = CurrentChoiceIndex;
        if (start == 0) return;

        CurrentChoiceIndex = (CurrentChoiceIndex - 1 + Menu.ItemOptions.Count) % Menu.ItemOptions.Count;
        if (CurrentChoiceIndex == start) return;

        if (CurrentChoiceIndex < CurrentOffset)
            PrevPage();
        else
            Display();

        if (!Player.IsBot && !string.IsNullOrEmpty(Config.Sound.ScrollUp))
            Player.ExecuteClientCommand($"play {Config.Sound.ScrollUp}");
    }

    private void SaveMenuState()
    {
        if (CapturedSteamId == 0)
            return;

        if (!MenuStateStorage.TryGetValue(CapturedSteamId, out var playerStates))
        {
            playerStates = [];
            MenuStateStorage[CapturedSteamId] = playerStates;
        }

        playerStates[Menu.Title] = new MenuState(
            Page,
            CurrentOffset,
            CurrentChoiceIndex,
            PrevPageOffsets.Reverse().ToArray());
    }

    private void RestoreMenuState()
    {
        if (CapturedSteamId == 0 ||
            !MenuStateStorage.TryGetValue(CapturedSteamId, out var playerStates) ||
            !playerStates.TryGetValue(Menu.Title, out var state))
        {
            return;
        }

        int count = Menu.ItemOptions.Count;
        if (count <= 0)
            return;

        int choice = Math.Clamp(state.CurrentChoiceIndex, 0, count - 1);
        int targetPage = choice / NumPerPage;
        Page = targetPage;
        CurrentOffset = targetPage * NumPerPage;
        CurrentChoiceIndex = choice;

        PrevPageOffsets.Clear();
        for (int p = 0; p < targetPage; p++)
        {
            PrevPageOffsets.Push(p * NumPerPage);
        }
    }

    public static void CleanupPlayerState(ulong steamId)
    {
        MenuStateStorage.Remove(steamId);
    }

    public static void CleanupAllStates()
    {
        MenuStateStorage.Clear();
    }

    private sealed record MenuState(int Page, int CurrentOffset, int CurrentChoiceIndex, int[] PrevPageOffsets);

    private static readonly Dictionary<ulong, Dictionary<string, MenuState>> MenuStateStorage = [];
}

public static class WasdMenuStateManager
{
    private static BasePlugin? _plugin;
    private static bool _registered;
    private static readonly Dictionary<string, CounterStrikeSharp.API.Modules.Commands.CommandInfo.CommandCallback> GlobalKeyCommands = [];

    internal static bool HasGlobalKeyCommands(BasePlugin plugin) => _registered && ReferenceEquals(_plugin, plugin);

    public static void RegisterEvents(BasePlugin plugin)
    {
        if (plugin == null || _registered)
            return;

        _plugin = plugin;
        _plugin.RegisterEventHandler<EventPlayerDisconnect>(OnPlayerDisconnect);
        _plugin.RegisterEventHandler<EventRoundEnd>(OnRoundEnd);

        GlobalKeyCommands.Clear();
        for (int i = 0; i <= 9; i++)
        {
            int key = i;
            string cmd = $"css_{i}";
            CounterStrikeSharp.API.Modules.Commands.CommandInfo.CommandCallback callback = (player, _) =>
            {
                if (player != null && player.IsValid)
                    MenuManager.OnKeyPress(player, key);
            };
            GlobalKeyCommands[cmd] = callback;
            _plugin.AddCommand(cmd, "Command Key Handler", callback);
        }

        _registered = true;
    }

    public static void UnregisterEvents()
    {
        if (_plugin == null || !_registered)
            return;

        foreach (var kvp in GlobalKeyCommands)
            _plugin.RemoveCommand(kvp.Key, kvp.Value);
        GlobalKeyCommands.Clear();

        _plugin.DeregisterEventHandler<EventPlayerDisconnect>(OnPlayerDisconnect);
        _plugin.DeregisterEventHandler<EventRoundEnd>(OnRoundEnd);
        _plugin = null;
        _registered = false;
        WasdMenuInstance.CleanupAllStates();
    }

    private static HookResult OnPlayerDisconnect(EventPlayerDisconnect @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player != null && player.IsValid)
        {
            ulong steamId = player.SteamID;
            ulong sessionKey = MenuManager.GetSessionKey(player);
            MenuManager.CleanupPlayerSession(sessionKey);
            if (steamId != 0 && steamId != sessionKey)
                MenuManager.CleanupPlayerSession(steamId);
            WasdMenuInstance.CleanupPlayerState(steamId);
            if (sessionKey != 0 && sessionKey != steamId)
                WasdMenuInstance.CleanupPlayerState(sessionKey);
        }

        return HookResult.Continue;
    }

    private static HookResult OnRoundEnd(EventRoundEnd @event, GameEventInfo info)
    {
        MenuManager.CloseAllMenus();
        WasdMenuInstance.CleanupAllStates();
        return HookResult.Continue;
    }
}
