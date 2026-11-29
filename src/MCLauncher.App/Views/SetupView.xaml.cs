using System.Windows;
using System.Windows.Controls;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class SetupView : UserControl
{
    public SetupView()
    {
        InitializeComponent();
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
