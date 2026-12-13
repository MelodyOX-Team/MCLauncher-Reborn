using System.IO;
using System.Windows;
using Microsoft.Win32;
using MCLauncher.Core.Services;

namespace MCLauncher.App;

// 外观主题：Light / Dark 两份字典键名一致，运行时整份替换；System 模式跟随 Windows 设置
public static class ThemeService
{
    private const string LightTheme = "Themes/Theme.Light.xaml";
    private const string DarkTheme = "Themes/Theme.Dark.xaml";

    private static bool _watchingSystem;
    private static AppTheme _mode = AppTheme.System;

    public static bool IsDark { get; private set; }

    public static void Initialize(AppTheme mode)
    {
        Apply(mode);

        if (_watchingSystem)
        {
            return;
        }

        _watchingSystem = true;

        // 系统切换浅色/深色时，只有「跟随系统」需要跟着变
        SystemEvents.UserPreferenceChanged += (_, _) =>
        {
            if (_mode != AppTheme.System)
            {
                return;
            }

            var app = Application.Current;
            app?.Dispatcher.BeginInvoke(() => Apply(AppTheme.System));
        };
    }

    public static void Apply(AppTheme mode)
    {
        _mode = mode;
        IsDark = mode switch
        {
            AppTheme.Dark => true,
            AppTheme.Light => false,
            _ => IsSystemDark(),
        };

        if (Application.Current is not { } app)
        {
            return;
        }

        var dictionaries = app.Resources.MergedDictionaries;
        var theme = new ResourceDictionary
        {
            Source = new Uri(IsDark ? DarkTheme : LightTheme, UriKind.Relative),
        };

        for (var i = 0; i < dictionaries.Count; i++)
        {
            if (IsThemeSource(dictionaries[i].Source))
            {
                dictionaries[i] = theme;
                return;
            }
        }

        dictionaries.Insert(0, theme);
    }

    private static bool IsThemeSource(Uri? source) =>
        source?.OriginalString.Contains("Themes/Theme.", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
