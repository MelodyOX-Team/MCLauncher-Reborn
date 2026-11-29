using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace MCLauncher.App;

public static class BrowserUtil
{
    // 注册表命令里的路径常常不带引号，只能靠程序名定位路径的结束位置。
    private static readonly string[] BrowserExecutableNames =
    {
        "firefox.exe", "msedge.exe", "chrome.exe", "brave.exe", "vivaldi.exe", "opera.exe",
        "chromium.exe", "360chrome.exe", "360se.exe", "qqbrowser.exe", "sogouexplorer.exe",
        "liebao.exe", "2345explorer.exe",
    };

    public static void OpenIncognito(string url, Action<Exception>? onFallback = null)
    {
        try
        {
            var browser = GetDefaultBrowserPath();
            var flag = GetIncognitoFlag(browser);
            if (browser is not null && flag is not null)
            {
                // 网址里可能带空格或引号，逐项加入 ArgumentList，拼成一个字符串会被拆错。
                var startInfo = new ProcessStartInfo(browser) { UseShellExecute = false };
                startInfo.ArgumentList.Add(flag);
                startInfo.ArgumentList.Add(url);
                Process.Start(startInfo);
                return;
            }
        }
        catch (Exception ex)
        {
            onFallback?.Invoke(ex);
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private static string? GetDefaultBrowserPath()
    {
        var progId = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\Shell\Associations\URLAssociations\http\UserChoice",
            "ProgId", null) as string;
        if (string.IsNullOrWhiteSpace(progId))
        {
            return null;
        }

        var command = Registry.GetValue(
            $@"HKEY_CLASSES_ROOT\{progId}\shell\open\command", null, null) as string;
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        // 通常形如 "C:\...\chrome.exe" -- "%1"，也可能不带引号。
        var byName = FindPathByExecutableName(command);
        if (byName is not null)
        {
            return byName;
        }

        var firstQuote = command.IndexOf('"');
        var secondQuote = firstQuote >= 0 ? command.IndexOf('"', firstQuote + 1) : -1;
        if (firstQuote >= 0 && secondQuote > firstQuote)
        {
            return command[(firstQuote + 1)..secondQuote];
        }
        var space = command.IndexOf(' ');
        return (space > 0 ? command[..space] : command).Trim();
    }

    // 路径可能带空格又没有引号，靠程序名定位结尾，否则会被截成 C:\Program。
    private static string? FindPathByExecutableName(string command)
    {
        var matchIndex = -1;
        var matchEnd = -1;

        foreach (var name in BrowserExecutableNames)
        {
            var index = command.IndexOf(name, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                continue;
            }

            // 取最靠前的一次匹配，靠后的可能出现在参数里。
            if (matchIndex < 0 || index < matchIndex)
            {
                matchIndex = index;
                matchEnd = index + name.Length;
            }
        }

        if (matchIndex < 0)
        {
            return null;
        }

        // 带引号的命令会连引号一起截到。
        return command[..matchEnd].Trim().Trim('"').Trim();
    }

    private static string? GetIncognitoFlag(string? browserPath)
    {
        var name = Path.GetFileNameWithoutExtension(browserPath ?? string.Empty)?.ToLowerInvariant();
        return name switch
        {
            "msedge" => "--inprivate",
            "firefox" => "-private-window",
            "opera" => "--private",
            // Chrome 系（含国产 Chromium 套壳）基本都兼容 --incognito。
            "chrome" or "brave" or "vivaldi" or "chromium"
                or "360chrome" or "360se" or "qqbrowser" or "sogouexplorer"
                or "liebao" or "2345explorer" => "--incognito",
            _ => null,
        };
    }
}
