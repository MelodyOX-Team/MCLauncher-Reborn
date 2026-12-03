using System.ComponentModel;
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
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is INotifyPropertyChanged oldViewModel)
        {
            oldViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (e.NewValue is INotifyPropertyChanged newViewModel)
        {
            newViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 取消、切换登录方式或登录完成后都要清空，避免下次打开看到上次的密码。
        if (e.PropertyName == nameof(AccountsViewModel.IsExternalDialogOpen)
            && sender is AccountsViewModel { IsExternalDialogOpen: false })
        {
            ExternalPasswordBox.Password = string.Empty;
        }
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
