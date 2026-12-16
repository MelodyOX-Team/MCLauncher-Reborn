using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class SetupView : UserControl
{
    public SetupView()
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
        if (sender is not SetupViewModel viewModel)
        {
            return;
        }

        // 关闭对话框时也清空：重开换账号时不能把上次的旧密码发给新账号 / 新服务器。
        if (e.PropertyName == nameof(SetupViewModel.IsOpen) && !viewModel.IsOpen)
        {
            ExternalPasswordBox.Password = string.Empty;
            return;
        }

        // 「添加账户」弹窗是主路径，关闭时同样不能把上一次输入的密码留在框里。
        if (e.PropertyName == nameof(SetupViewModel.IsAddAccountOpen) && !viewModel.IsAddAccountOpen)
        {
            ExternalPasswordBox.Password = string.Empty;
            return;
        }

        // 切到微软/离线登录后清空，避免把上一个外置账号的密码提交给新账号。
        if (e.PropertyName == nameof(SetupViewModel.IsExternalMode) && !viewModel.IsExternalMode)
        {
            ExternalPasswordBox.Password = string.Empty;
            return;
        }

        // 切换认证服务器或改自定义地址后清空，避免把上一个服务器的密码发给新服务器。
        if (e.PropertyName is nameof(SetupViewModel.SelectedExternalServer)
            or nameof(SetupViewModel.CustomServerUrl))
        {
            ExternalPasswordBox.Password = string.Empty;
        }
    }

    // PasswordBox 不能绑定，密码直接取。
    private async void OnExternalLoginClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SetupViewModel viewModel)
        {
            return;
        }

        var password = ExternalPasswordBox.Password;
        ExternalPasswordBox.Password = string.Empty;
        await viewModel.LoginExternalAsync(password);
    }
}
