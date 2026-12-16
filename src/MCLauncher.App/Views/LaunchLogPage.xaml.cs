using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class LaunchLogPage : UserControl
{
    private string _lastText = string.Empty;
    private bool _isAtBottom = true;
    private int _lastResetVersion;
    private bool _skipLoadedScroll;

    public LaunchLogPage()
    {
        InitializeComponent();
        LogBox.TextChanged += OnLogTextChanged;
        LogBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
        _lastText = LogBox.Text ?? string.Empty;

        // 页面被缓存复用，导航回来时重读一次 latest.log。
        Loaded += (_, _) =>
        {
            _skipLoadedScroll = false;
            if (DataContext is LaunchLogViewModel viewModel)
            {
                _lastResetVersion = viewModel.LogTextResetVersion;
                viewModel.RefreshFromFile();
            }

            // 首次显示时内容可能早于事件监听设置完毕，补一次滚到底部；
            // 若本次加载切换了日志源（版本递增），不补偿滚动，避免违背换源不跟随。
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_isAtBottom && !_skipLoadedScroll)
                {
                    LogBox.ScrollToEnd();
                }
            }));
        };
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 只有垂直偏移变化（用户滚动或程序化滚动）才更新跟随标记：
        // 初始布局与内容撑高引起的视口/范围变化不能把尚未滚动的视图误判为“用户上翻”。
        if (e.VerticalChange != 0)
        {
            _isAtBottom = LogBox.VerticalOffset >= LogBox.ExtentHeight - LogBox.ViewportHeight - 2;
        }
    }

    private void OnLogTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = LogBox.Text ?? string.Empty;
        var previous = _lastText;
        _lastText = text;

        var resetVersion = (DataContext as LaunchLogViewModel)?.LogTextResetVersion ?? _lastResetVersion;
        var isReplaced = resetVersion != _lastResetVersion;
        _lastResetVersion = resetVersion;

        if (text.Length == 0)
        {
            // 日志被清空后视图没有旧内容，下一次出现新内容时按底部跟随。
            _isAtBottom = true;
            return;
        }

        if (string.Equals(text, previous, StringComparison.Ordinal))
        {
            return;
        }

        if (previous.Length > 0 && isReplaced)
        {
            // 本次加载期间切换到另一日志源：不跟随，同时让 Loaded 的补偿滚动也让位。
            _skipLoadedScroll = true;
        }

        if (!_isAtBottom)
        {
            return;
        }

        // 首次有内容显示，或同一日志源的连续更新（含超过 3000 行裁剪后的整段重建）都滚到底部；
        // 清空或切换日志源会递增 LogTextResetVersion，不跟随。
        if (previous.Length == 0 || !isReplaced)
        {
            LogBox.ScrollToEnd();
        }
    }
}
