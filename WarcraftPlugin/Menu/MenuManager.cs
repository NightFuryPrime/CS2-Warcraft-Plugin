using CounterStrikeSharp.API.Core;
using CS2MenuManager.API.Class;
using CS2MenuManager.API.Enum;
using CS2MenuManager.API.Menu;
using MenuApi = CS2MenuManager.API.Class.MenuManager;

namespace WarcraftPlugin.Menu;

internal static class MenuManager
{
    internal static void OpenMainMenu(CCSPlayerController player, Menu menu, int? selectedOptionIndex = null)
    {
        if (player == null || !player.IsValid || menu == null)
            return;

        var plugin = WarcraftPlugin.Instance;
        var preference = plugin.GetMenuPreference(player);
        var title = MenuText.ApplyScale(menu.Title, preference.Scale);
        if (preference.Type is WarcraftMenuType.ChatMenu or WarcraftMenuType.ConsoleMenu)
            title = MenuText.ToPlainText(title);

        BaseMenu renderedMenu = MenuApi.MenuByType(preference.Type.ToString(), title, plugin);
        renderedMenu.MenuTime = 0;
        renderedMenu.ExitButton = true;

        foreach (MenuOption option in menu.Options)
        {
            string display = option.OptionDisplay ?? string.Empty;
            if (!string.IsNullOrEmpty(option.SubOptionDisplay))
            {
                display = $"{display}<br>{option.SubOptionDisplay}";
            }

            display = MenuText.ApplyScale(display, preference.Scale);
            if (preference.Type is WarcraftMenuType.ChatMenu or WarcraftMenuType.ConsoleMenu)
                display = MenuText.ToPlainText(display);

            ItemOption item = renderedMenu.AddItem(display, (p, _) =>
            {
                if (p == null || !p.IsValid)
                    return;

                option.OnChoose?.Invoke(p, option);
            });

            item.PostSelectAction = PostSelectAction.Nothing;
        }

        if (renderedMenu.ItemOptions.Count == 0)
            return;

        if (selectedOptionIndex.HasValue)
            renderedMenu.DisplayAt(player, selectedOptionIndex.Value, 0);
        else
            renderedMenu.Display(player, 0);
    }

    internal static void CloseMenu(CCSPlayerController player)
    {
        if (player == null)
            return;

        MenuApi.CloseActiveMenu(player);
    }

    internal static Menu CreateMenu(string title = "", int resultsBeforePaging = 4)
    {
        return new Menu(title, resultsBeforePaging);
    }
}
