using System.Runtime.InteropServices;

namespace MCLauncher.App;

internal static class DisplayMetrics
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    public static (int Width, int Height) PrimaryScreenSize()
    {
        var width = GetSystemMetrics(SmCxScreen);
        var height = GetSystemMetrics(SmCyScreen);
        return width > 0 && height > 0 ? (width, height) : (0, 0);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
