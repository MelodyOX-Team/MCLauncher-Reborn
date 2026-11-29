using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class VersionsPage : UserControl
{
    public VersionsPage()
    {
        InitializeComponent();
    }

    private void OnInstanceDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 双击「启动 / 管理」这类图标按钮时别顺手进管理页。
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        if (DataContext is VersionsViewModel { SelectedInstance: { } row })
        {
            row.Owner.ManageCommand.Execute(row);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match)
            {
                return match;
            }

            element = System.Windows.Media.VisualTreeHelper.GetParent(element);
        }

        return null;
    }
}
