namespace MCLauncher.Core.Utils;

public static class DefaultWindowSize
{
    public const int FallbackWidth = 854;

    public const int FallbackHeight = 480;

    public static (int Width, int Height) Choose(int screenWidth, int screenHeight)
    {
        if (screenWidth < 320 || screenHeight < 240)
        {
            return (FallbackWidth, FallbackHeight);
        }

        if (PresetForHeight(screenHeight) is { } preset && Fits(preset.Width, preset.Height, screenWidth, screenHeight))
        {
            return preset;
        }

        return Fit(screenWidth, screenHeight);
    }

    private static (int Width, int Height)? PresetForHeight(int screenHeight) => screenHeight switch
    {
        >= 4320 => (3840, 2160),
        >= 2160 => (2560, 1440),
        >= 1440 => (1920, 1080),
        >= 900 => (1280, 720),
        >= 700 => (850, 480),
        _ => null,
    };

    private static bool Fits(int width, int height, int screenWidth, int screenHeight) =>
        width <= screenWidth * 0.9 && height <= screenHeight * 0.85;

    private static (int Width, int Height) Fit(int screenWidth, int screenHeight)
    {
        var maxWidth = Math.Max(320, (int)(screenWidth * 0.85));
        var maxHeight = Math.Max(240, (int)(screenHeight * 0.80));

        var height = Math.Min(maxHeight, maxWidth * 9 / 16);
        var width = Math.Min(maxWidth, height * 16 / 9);

        width = Math.Max(width, Math.Min(FallbackWidth, maxWidth));
        height = Math.Max(height, Math.Min(FallbackHeight, maxHeight));

        return (Math.Max(width, 320), Math.Max(height, 240));
    }
}
