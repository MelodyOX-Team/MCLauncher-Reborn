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
        // 切到微软/离线登录后清空，避免把上一个外置账号的密码提交给新账号。
        if (e.PropertyName == nameof(SetupViewModel.IsExternalMode)
            && sender is SetupViewModel { IsExternalMode: false })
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
