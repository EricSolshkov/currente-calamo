using System.Windows;

namespace CurrenteCalamo;

public partial class App : Application
{
    public const string DisplayName = "游毫越案";
    public const string ProductId = "currente-calamo";

    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Share the mutex with older builds so only one instance can route input.
        _mutex = new Mutex(true, @"Local\CrossDeviceCursor.Desktop.1", out bool first);
        if (!first)
        {
            MessageBox.Show($"{DisplayName}已在运行，双击任务栏通知区的图标即可打开。", DisplayName);
            Shutdown();
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
