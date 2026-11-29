using System.Windows;

namespace MCLauncher.App;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();

        var version = typeof(App).Assembly.GetName().Version;
        VersionText.Text = version is null
            ? string.Empty
            : $"v{version.Major}.{version.Minor}.{version.Build}";
    }

    public event EventHandler? SkipClicked;

    // 跳过之后不让后续阶段文案覆盖「正在跳过…」。
    private bool _skipRequested;

    public void SetStatus(string text)
    {
        if (_skipRequested)
        {
            return;
        }

        StatusText.Text = text;
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        SkipButton.IsEnabled = false;
        SetStatus("正在跳过…");
        _skipRequested = true;
        SkipClicked?.Invoke(this, EventArgs.Empty);
    }
}
