namespace MCLauncher.App;

public static class UiThread
{
    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        // 调用方多是下载/启动的后台线程，用 BeginInvoke 免得两边互相等。
        dispatcher.BeginInvoke(action);
    }
}
