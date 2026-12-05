using System.Windows;
using System.Windows.Controls;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class ConnectPage : UserControl
{
    public ConnectPage()
    {
        InitializeComponent();
        IsVisibleChanged += OnIsVisibleChanged;
    }

    // 从其他页面切回联机页时重新读取「游戏启动后」设置，避免提示停留在旧状态。
    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is ConnectViewModel vm)
        {
            vm.RefreshLauncherVisibilityReminder();
        }
    }
}
