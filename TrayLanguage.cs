using System.Globalization;
using System.Runtime.InteropServices;

internal sealed record TrayLanguage(
    string KeepDisplay,
    string AutoStart,
    string AllowSleep,
    string Exit,
    string AutoStartError,
    string PowerRequestError,
    string Working,
    string Cooldown,
    string SleepAllowed,
    string TaskStarted,
    string HiddenDesktops)
{
    private static readonly TrayLanguage English = new(
        KeepDisplay: "Keep the display on",
        AutoStart: "Start at sign-in",
        AllowSleep: "Allow sleep now",
        Exit: "Exit",
        AutoStartError: "Windows could not change the startup entry.",
        PowerRequestError: "Power request failed",
        Working: "Agents working",
        Cooldown: "Cooldown",
        SleepAllowed: "Sleep allowed",
        TaskStarted: "{0} started a task.",
        HiddenDesktops: "Hidden desktops ({0})");

    private static readonly TrayLanguage Russian = new(
        KeepDisplay: "Оставлять экран включённым",
        AutoStart: "Автозапуск при входе",
        AllowSleep: "Разрешить сон сейчас",
        Exit: "Выйти",
        AutoStartError: "Windows не разрешила изменить автозапуск.",
        PowerRequestError: "Ошибка запроса питания",
        Working: "Агенты работают",
        Cooldown: "До разрешения сна",
        SleepAllowed: "Сон разрешён",
        TaskStarted: "{0} начал задачу.",
        HiddenDesktops: "Скрытые рабочие столы ({0})");

    private static readonly TrayLanguage ChineseSimplified = new(
        KeepDisplay: "保持屏幕常亮",
        AutoStart: "登录 Windows 时启动",
        AllowSleep: "立即允许睡眠",
        Exit: "退出",
        AutoStartError: "Windows 无法更改启动项。",
        PowerRequestError: "电源请求失败",
        Working: "代理正在运行",
        Cooldown: "距离允许睡眠",
        SleepAllowed: "已允许睡眠",
        TaskStarted: "{0} 开始了一项任务。",
        HiddenDesktops: "隐藏桌面（{0}）");

    private static readonly TrayLanguage ChineseTraditional = new(
        KeepDisplay: "保持螢幕開啟",
        AutoStart: "登入 Windows 時啟動",
        AllowSleep: "立即允許睡眠",
        Exit: "結束",
        AutoStartError: "Windows 無法變更啟動項目。",
        PowerRequestError: "電源要求失敗",
        Working: "代理程式執行中",
        Cooldown: "距離允許睡眠",
        SleepAllowed: "已允許睡眠",
        TaskStarted: "{0} 開始了一項工作。",
        HiddenDesktops: "隱藏桌面（{0}）");

    public static TrayLanguage ForWindowsDisplayLanguage()
    {
        try
        {
            return For(CultureInfo.GetCultureInfo(GetUserDefaultUILanguage()));
        }
        catch (CultureNotFoundException)
        {
            return English;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    public static TrayLanguage For(CultureInfo uiCulture)
    {
        for (var culture = uiCulture; !culture.Equals(CultureInfo.InvariantCulture); culture = culture.Parent)
        {
            switch (culture.Name)
            {
                case "ru":
                    return Russian;
                case "zh-Hant":
                    return ChineseTraditional;
                case "zh-Hans":
                case "zh":
                    return ChineseSimplified;
            }
        }
        return English;
    }
}
