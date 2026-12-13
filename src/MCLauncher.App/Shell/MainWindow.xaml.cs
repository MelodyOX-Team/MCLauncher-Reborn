using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using MCLauncher.App.ViewModels;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Logging;
using MCLauncher.Core.Services;

namespace MCLauncher.App.Shell;

public partial class MainWindow : Window
{
    private const string ProjectUrl = "https://melodyox.github.io";

    private const int DwmWindowCornerPreference = 33;

    private const int DwmWindowCornerRound = 2;

    // 拖拽停在窗口内时持续刷新，离开或取消后自动收起。
    private readonly DispatcherTimer _dropHintTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    private long _lastFileDragTicks;

    public MainWindow()
    {
        InitializeComponent();
        _dropHintTimer.Tick += OnDropHintTimerTick;
    }

    private void OnDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnFileDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || IsBlockingOverlayOpen())
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        ShowDropHint();
        e.Handled = true;
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || IsBlockingOverlayOpen())
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        ShowDropHint();
        e.Handled = true;
    }

    private void OnFileDragLeave(object sender, DragEventArgs e)
    {
        // 子元素间移动也会冒泡 DragLeave，Esc 取消时也不可靠，真正离开交给计时器兜底。
        var position = e.GetPosition(this);
        if (position.X < 0 || position.Y < 0
            || position.X > ActualWidth || position.Y > ActualHeight)
        {
            HideDropHint();
        }
    }

    private async void OnFileDrop(object sender, DragEventArgs e)
    {
        HideDropHint();
        e.Handled = true;

        if (IsBlockingOverlayOpen()
            || e.Data.GetData(DataFormats.FileDrop) is not string[] paths
            || paths.Length == 0)
        {
            return;
        }

        if (DataContext is ShellViewModel shell)
        {
            await shell.HandleDropAsync(paths);
        }
    }

    private void ShowDropHint()
    {
        _lastFileDragTicks = Stopwatch.GetTimestamp();
        DropHint.Visibility = Visibility.Visible;

        if (!_dropHintTimer.IsEnabled)
        {
            _dropHintTimer.Start();
        }
    }

    private void HideDropHint()
    {
        _dropHintTimer.Stop();
        DropHint.Visibility = Visibility.Collapsed;
    }

    private void OnDropHintTimerTick(object? sender, EventArgs e)
    {
        if (Stopwatch.GetElapsedTime(_lastFileDragTicks) < _dropHintTimer.Interval)
        {
            return;
        }

        HideDropHint();
    }

    private bool IsBlockingOverlayOpen() =>
        DataContext is ShellViewModel shell && (shell.Setup.IsOpen || shell.Crash.IsOpen);

    private void OnCreditClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(ProjectUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"打开项目主页失败：{ex.Message}");
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var preference = DwmWindowCornerRound;
            _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        PersistWindowState();
        base.OnClosing(e);
    }

    private void PersistWindowState()
    {
        if (!App.Services.TryResolve<ConfigService>(out var config) || config is null)
        {
            return;
        }

        try
        {
            // 最大化时记录的是最大化尺寸，不能写回配置；启动页阶段窗口尚未显示，0×0 也不能落盘。
            if (WindowState == WindowState.Normal
                && IsLoaded
                && ActualWidth > 0
                && ActualHeight > 0)
            {
                config.Settings.WindowWidth = (int)Math.Round(ActualWidth);
                config.Settings.WindowHeight = (int)Math.Round(ActualHeight);
            }

            if (config.Save())
            {
                // 关窗时已落盘，标记后 OnExit 不再重复保存。
                App.ConfigSavedOnExit = true;
            }
            else
            {
                Log.Default.Warn("关闭时保存设置失败");
            }
        }
        catch (Exception ex)
        {
            // 保存失败只记录日志，不阻塞关闭。
            Log.Default.Error("关闭时保存设置失败", ex);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
