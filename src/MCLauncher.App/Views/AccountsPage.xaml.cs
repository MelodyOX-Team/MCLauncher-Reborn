using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class AccountsPage : UserControl
{
    public AccountsPage()
    {
        InitializeComponent();
    }

    private void OnAccountRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListViewItem { DataContext: AccountItem item } &&
            DataContext is AccountsViewModel viewModel)
        {
            e.Handled = true;

            // 设当前账号会重建列表，等这次双击事件结束再执行。
            Dispatcher.BeginInvoke(() => viewModel.SetCurrent(item));
        }
    }

    private async void OnChangeSkinClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountsViewModel viewModel)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Minecraft 皮肤",
            Filter = "皮肤图片 (*.png)|*.png",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            await viewModel.ApplySkinFileAsync(dialog.FileName);
        }
    }

    // PasswordBox 不能绑定，密码直接取。
    private async void OnExternalLoginClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountsViewModel viewModel)
        {
            return;
        }

        var password = ExternalPasswordBox.Password;
        ExternalPasswordBox.Password = string.Empty;
        await viewModel.LoginExternalAsync(password);
    }
}
