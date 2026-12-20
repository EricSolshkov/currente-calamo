using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;

namespace CurrenteCalamo;

internal sealed class Indicators : IDisposable
{
    private readonly Forms.NotifyIcon _tray;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.ToolStripItem _stop;
    private readonly Icon _icon;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1450) };
    private readonly TextBlock _text = new()
    {
        Foreground = System.Windows.Media.Brushes.White, FontSize = 15,
        FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Microsoft YaHei UI")
    };
    private readonly Window _overlay;

    public Indicators(Action show, Action stop, Action exit)
    {
        using var resource = Application.GetResourceStream(new Uri($"/{App.ProductId};component/UI/App.ico", UriKind.Relative)).Stream;
        _icon = new Icon(resource, 32, 32);
        _menu.Items.Add($"打开{App.DisplayName}", null, (_, _) => show());
        _stop = _menu.Items.Add("停止共享", null, (_, _) => stop());
        _menu.Items.Add("退出", null, (_, _) => exit());
        _tray = new Forms.NotifyIcon { Icon = _icon, Text = App.DisplayName, ContextMenuStrip = _menu, Visible = true };
        _tray.DoubleClick += (_, _) => show();
        _overlay = new Window
        {
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
            AllowsTransparency = true, Topmost = true, ResizeMode = ResizeMode.NoResize,
            Background = System.Windows.Media.Brushes.Transparent, SizeToContent = SizeToContent.WidthAndHeight,
            IsHitTestVisible = false, Focusable = false,
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(240, 19, 39, 64)),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 11, 20, 11),
                Child = _text
            }
        };
        _overlay.SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(_overlay).Handle;
            const int exStyle = -20, transparent = 0x20, noActivate = 0x08000000, toolWindow = 0x80;
            SetWindowLong(hwnd, exStyle, GetWindowLong(hwnd, exStyle) | transparent | noActivate | toolWindow);
        };
        _timer.Tick += (_, _) => { _timer.Stop(); _overlay.Hide(); };
        _overlay.SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            _overlay.Left = area.Left + (area.Width - _overlay.ActualWidth) / 2;
        };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint hwnd, int index, int value);

    public void Update(string text, bool running, bool popup)
    {
        _tray.Text = $"{App.DisplayName}  ·  {text}";
        _stop.Enabled = running;
        if (!popup) return;
        _text.Text = text;
        _overlay.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var area = SystemParameters.WorkArea;
        _overlay.Left = area.Left + (area.Width - _overlay.DesiredSize.Width) / 2;
        _overlay.Top = area.Top + 30;
        _overlay.Show();
        _timer.Stop();
        _timer.Start();
    }

    public void Dispose()
    {
        _timer.Stop();
        _overlay.Close();
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _icon.Dispose();
    }
}
