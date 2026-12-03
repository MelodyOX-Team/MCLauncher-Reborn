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

        // 只有双击落在列表项上才进管理页，空白区域不响应。
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is null)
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

            // OriginalSource 可能是 Run 这类 ContentElement，不能直接用 VisualTreeHelper。
            element = element is System.Windows.Media.Visual
                ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return null;
    }
}
