using System.Windows.Controls;
using System.Windows.Input;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Views;

public partial class InstanceManagePage : UserControl
{
    public InstanceManagePage()
    {
        InitializeComponent();
    }

    // Popup 用 StaysOpen=True，点击按钮时可正常切换；点击页面其它区域时在这里手动关闭，
    // 避免 StaysOpen=False 在按钮按下时抢先关闭并让同一次点击又重新打开弹窗。
    private void OnPagePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not InstanceManageViewModel vm || !vm.IsFilterPopupOpen)
        {
            return;
        }

        if (FilterButton.IsMouseOver || FilterPopup.Child.IsMouseOver)
        {
            return;
        }

        vm.IsFilterPopupOpen = false;
    }
}
