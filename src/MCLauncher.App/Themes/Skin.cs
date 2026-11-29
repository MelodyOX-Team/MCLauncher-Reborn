using System.Windows.Media;

namespace MCLauncher.App.Themes;

public static class Skin
{
    public const double CornerRadius = 8;

    public static readonly Uri BackgroundImage = new("pack://application:,,,/Assets/default-bg.jpg");

    public static readonly SolidColorBrush ContentPanel = Frozen(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));

    public static readonly SolidColorBrush NavPanel = Frozen(Color.FromArgb(0x59, 0x00, 0x00, 0x00));

    public static LinearGradientBrush ButtonBackground { get; } = CreateButtonBrush();

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateButtonBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(0, 1),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFC, 0xFC, 0xFC), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xED, 0xED, 0xED), 0.5));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xDE, 0xDE, 0xDE), 1));
        brush.Freeze();
        return brush;
    }
}
