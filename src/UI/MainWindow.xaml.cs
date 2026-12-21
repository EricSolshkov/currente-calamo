using System.ComponentModel;
using System.Net;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace CurrenteCalamo;

public partial class MainWindow : Window
{
    private readonly bool _preview;
    private string _localCode;
    private string _peerName = "";
    private bool _connected, _showLocal, _closing;
    private readonly bool _initialized;
    private readonly SharingLifetime _lifetime = new();
    private CancellationTokenSource? _stop;
    private Task? _running;
    private Indicators? _indicators;
    private Rules _activeRules = new();
    private Rules? _savedLocalRules;

    private Device Role => ReceiverRole.IsChecked == true ? Device.Receiver : Device.Source;
    private bool Running => _stop != null;
    private string SourceCode => Pairing.Normalize(
        ReadableCode.Visibility == Visibility.Visible ? ReadableCode.Text : RemoteCode.Password);

    public MainWindow() : this(Settings.Load(), Lan.LocalAddresses(), false) { }

    internal MainWindow(Settings settings, string[] addresses, bool preview)
    {
        _preview = preview;
        InitializeComponent();
        Title = $"{App.DisplayName} · 局域网键鼠共享  v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}";
        LocalName.Text = Environment.MachineName;
        RemoteAddress.Text = settings.Address;
        RemoteCode.Password = Settings.Reveal(settings.SavedPeerCode);
        _localCode = Settings.Reveal(settings.SavedLocalCode);
        if (!Pairing.Valid(_localCode)) _localCode = Pairing.Generate();
        SetAddresses(addresses, settings.BindAddress);
        SourceRole.IsChecked = settings.Role == Device.Source;
        ReceiverRole.IsChecked = settings.Role == Device.Receiver;
        ConnectionTab.IsChecked = true;
        ShortcutKey.Items.Add("关闭");
        for (int i = 1; i <= 12; i++) ShortcutKey.Items.Add($"F{i}");
        ExitEdge.SelectionChanged += (_, _) => DwellPanel.IsEnabled = ExitEdge.SelectedIndex > 0;
        ShortcutKey.SelectionChanged += (_, _) => ShortcutMode.IsEnabled = ShortcutKey.SelectedIndex > 0;
        ShowRules(settings.Rules);
        SyncClipboard.IsChecked = settings.Clipboard;
        SyncImages.IsChecked = settings.ClipboardImages;
        ImageLimit.Maximum = Settings.MaxImageMiB;
        ImageLimit.Value = settings.ImageLimitMiB;
        ClipMode.SelectedIndex = settings.ClipboardOnSwitch ? 1 : 0;
        SyncClipboard.Checked += (_, _) => RefreshClipboard();
        SyncClipboard.Unchecked += (_, _) => RefreshClipboard();
        SyncImages.Checked += (_, _) => RefreshClipboard();
        SyncImages.Unchecked += (_, _) => RefreshClipboard();
        Overlay.IsChecked = settings.ShowStatus;
        _initialized = true;
        RefreshView();
        if (preview) return;
        SourceInitialized += (_, _) =>
        {
            _indicators = new Indicators(Restore, Stop, Close);
            SystemEvents.SessionSwitch += SessionChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
            RefreshView();
        };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e) =>
        Dispatcher.InvokeAsync(() => HandleSession(e.Reason), System.Windows.Threading.DispatcherPriority.Send);

    private void HandleSession(SessionSwitchReason reason)
    {
        switch (reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                _lifetime.Lock();
                break;
            case SessionSwitchReason.SessionUnlock:
                _lifetime.Unlock();
                break;
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                if (WindowsSession.Unlocked() == true) _lifetime.Unlock();
                break;
            case SessionSwitchReason.SessionLogoff:
                Stop();
                return;
            default: return;
        }
        RefreshPause();
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is not (PowerModes.Suspend or PowerModes.Resume)) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (e.Mode == PowerModes.Suspend) _lifetime.Suspend();
            else _lifetime.Wake(WindowsSession.Unlocked() == true);
            RefreshPause();
        }, System.Windows.Threading.DispatcherPriority.Send);
    }

    private void RefreshPause()
    {
        if (_lifetime.Paused)
        {
            _showLocal = false;
            HidePeerCode();
        }
        RefreshView();
        if (Running && _lifetime.Paused) Say("共享已暂停，解锁后自动重新连接。");
    }

    private void Restore()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_preview || e.Cancel) return;
        if (_running is { IsCompleted: false })
        {
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            Stop();
            await _running;
            _ = Dispatcher.InvokeAsync(Close);
            return;
        }
        SystemEvents.SessionSwitch -= SessionChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        _indicators?.Dispose();
        _indicators = null;
        try { ReadSettings().Save(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { }
    }

    private void SetAddresses(string[] addresses, string? selected)
    {
        ListenAddress.ItemsSource = addresses;
        ListenAddress.SelectedItem = selected;
        if (ListenAddress.SelectedIndex < 0 && addresses.Length > 0) ListenAddress.SelectedIndex = 0;
    }

    private void RefreshAddresses(object sender, RoutedEventArgs e)
    {
        SetAddresses(Lan.LocalAddresses(), ListenAddress.SelectedItem as string);
        RefreshView();
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        RefreshPage();
        if (!Running && ConnectionTab.IsChecked == true) RefreshView();
        Scroll.ScrollToTop();
    }

    private void RoleChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _showLocal = false;
        HidePeerCode();
        RefreshView();
    }

    private void HidePeerCode()
    {
        if (ReadableCode.Visibility != Visibility.Visible) return;
        RemoteCode.Password = ReadableCode.Text;
        ReadableCode.Text = "";
        ReadableCode.Visibility = Visibility.Collapsed;
        RemoteCode.Visibility = Visibility.Visible;
        ShowCode.Content = "显示";
    }

    private void ToggleCode(object sender, RoutedEventArgs e)
    {
        if (RemoteCode.Visibility == Visibility.Collapsed) { HidePeerCode(); return; }
        ReadableCode.Text = RemoteCode.Password;
        RemoteCode.Visibility = Visibility.Collapsed;
        ReadableCode.Visibility = Visibility.Visible;
        ShowCode.Content = "隐藏";
    }

    private void RenderLocalCode()
    {
        LocalCode.Text = _showLocal ? Pairing.Display(_localCode) : new string('•', 24);
        RevealCode.Content = _showLocal ? "隐藏" : "显示";
    }
    private void ToggleLocalCode(object sender, RoutedEventArgs e)
    {
        _showLocal = !_showLocal;
        RenderLocalCode();
    }

    private void Regenerate(object sender, RoutedEventArgs e)
    {
        _localCode = Pairing.Generate();
        _showLocal = true;
        RenderLocalCode();
        Say("已生成新码，请在键盘端更新配对码。");
    }

    private Rules ReadRules() => new()
    {
        OnMove = MoveRule.IsChecked == true, OnClick = ClickRule.IsChecked == true,
        OnWheel = WheelRule.IsChecked == true, Distance = (int)Distance.Value, Dwell = (int)Dwell.Value,
        Exit = (Edge)ExitEdge.SelectedIndex, FunctionKey = ShortcutKey.SelectedIndex,
        Shortcut = (ShortcutAction)ShortcutMode.SelectedIndex
    };

    private void ShowRules(Rules rules)
    {
        MoveRule.IsChecked = rules.OnMove;
        ClickRule.IsChecked = rules.OnClick;
        WheelRule.IsChecked = rules.OnWheel;
        Distance.Value = rules.Distance;
        Dwell.Value = rules.Dwell;
        ExitEdge.SelectedIndex = (int)rules.Exit;
        ShortcutKey.SelectedIndex = rules.FunctionKey;
        ShortcutMode.SelectedIndex = (int)rules.Shortcut;
    }

    private Settings ReadSettings() => new()
    {
        Role = Role, Address = RemoteAddress.Text.Trim(), BindAddress = ListenAddress.SelectedItem as string ?? "",
        SavedLocalCode = Settings.Protect(_localCode),
        SavedPeerCode = Settings.Protect(Pairing.Valid(SourceCode) ? SourceCode : ""),
        Rules = ReadRules(), Clipboard = SyncClipboard.IsChecked == true, ClipboardOnSwitch = ClipMode.SelectedIndex == 1,
        ClipboardImages = SyncImages.IsChecked == true, ImageLimitMiB = (int)ImageLimit.Value,
        ShowStatus = Overlay.IsChecked == true
    };

    private void RefreshPage()
    {
        bool connection = ConnectionTab.IsChecked == true, rules = RulesTab.IsChecked == true;
        ConnectionPage.Visibility = connection ? Visibility.Visible : Visibility.Collapsed;
        RulesPage.Visibility = rules ? Visibility.Visible : Visibility.Collapsed;
        ClipboardPage.Visibility = !connection && !rules ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text = connection ? "连接设备" : rules ? "切换规则" : "共享剪贴板";
        Subtitle.Text = connection
            ? _connected ? "共享已开启。可最小化窗口，双击通知区图标重新打开。"
                : _checkingFirewall ? "开启接收前，检查所选网络的 Windows 防火墙规则。"
                : Role == Device.Receiver ? "在这台电脑上开启接收，再到键盘端输入地址和配对码。"
                : "两台电脑各运行一份，先在另一台电脑上开启接收。"
            : rules
                ? Role == Device.Receiver ? _connected ? "以下是键盘端正在使用的规则，接收端仅可调整本机提示。"
                    : "切换规则由键盘端统一设置，连接后可在这里查看。"
                : Running ? "如需调整规则，请先在「连接设备」中停止共享。" : "可以组合多种触发方式。启动连接时，规则会同时应用到两台电脑。"
                : Running ? "如需更改，请先在「连接设备」中停止共享。" : "两台电脑都开启后，才会在本次连接中同步。";
    }

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

    private void RefreshClipboard()
    {
        SyncImages.IsEnabled = SyncClipboard.IsEnabled = !Running;
        ImageLimit.IsEnabled = !Running && SyncImages.IsChecked == true;
        ClipMode.IsEnabled = !Running && (SyncClipboard.IsChecked == true || SyncImages.IsChecked == true);
    }

    private void RefreshView()
    {
        RefreshPage();
        bool source = Role == Device.Source;
        LivePanel.Visibility = _connected ? Visibility.Visible : Visibility.Collapsed;
        Setup.Visibility = _connected || FirewallPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        SourceFields.Visibility = source ? Visibility.Visible : Visibility.Collapsed;
        ReceiverFields.Visibility = source ? Visibility.Collapsed : Visibility.Visible;
        Roles.IsEnabled = Refresh.IsEnabled = ListenAddress.IsEnabled = ResetCode.IsEnabled =
            SourceFields.IsEnabled = !Running;
        RuleFields.IsEnabled = !Running && source;
        RuleFields.Visibility = source || _connected ? Visibility.Visible : Visibility.Collapsed;
        RefreshClipboard();
        RenderLocalCode();
        Start.Content = _checkingFirewall ? "取消接收" : Running ? "停止共享" : source ? "连接接收端" : "开启接收";
        Start.IsDefault = !_checkingFirewall;
        bool busy = Running || _checkingFirewall;
        Start.Background = busy ? Brush("#B13A43") : (Brush)FindResource("Blue");
        BadgeText.Text = Running && _lifetime.Paused ? "已暂停" :
            _checkingFirewall ? "防火墙检查" : _connected ? "已连接" : Running ? "等待连接" : "未连接";
        Lamp.Fill = Brush(_connected ? "#12916E" : busy ? "#CE780D" : "#8296AC");
        Badge.Background = Brush(_connected ? "#D9F5EA" : busy ? "#FFF1D8" : "#E3EAF3");
        BadgeText.Foreground = Brush(_connected ? "#086350" : busy ? "#8E500C" : "#49637E");
        if (_connected) return;
        SideState.Text = "键鼠在本机";
        ClipStatus.Text = Running ? "等待对端连接" : "尚未连接";
        _indicators?.Update(Running && _lifetime.Paused ? "已暂停" : _checkingFirewall ? "防火墙检查" :
            Running ? "等待连接" : "共享已停止", Running, false);
        if (!Running)
        {
            bool noLan = !source && ListenAddress.SelectedIndex < 0;
            Say(noLan ? "未找到局域网 IPv4 地址，请连接网络后刷新。"
                : source ? MoveRule.IsChecked == true ? $"移动鼠标 {(int)Distance.Value} 像素即可让键盘跟过去。" : "将按「切换规则」中的设置转发输入。"
                : "请选择与键盘端处于同一局域网的地址。", noLan);
        }
    }

    private void Say(string detail, bool warning = false)
    {
        Info.Text = detail;
        Info.Foreground = warning ? Brush("#B13A43") : (Brush)FindResource("Subtle");
    }

    internal void SetTarget(Route route, bool popup)
    {
        string source = Role == Device.Source ? Environment.MachineName : _peerName;
        string receiver = Role == Device.Receiver ? Environment.MachineName : _peerName;
        bool local = route == Route.Local;
        string what = route == Route.Both ? "键鼠" : "键盘";
        string destination = local ? source : receiver;
        SourceName.Text = source;
        ReceiverName.Text = receiver;
        SourceHint.Text = Role == Device.Source ? "键盘端 · 本机" : "键盘端";
        ReceiverHint.Text = Role == Device.Receiver ? "接收端 · 本机" : "接收端";
        LeftBox.Background = Brush(local ? "#D9F5EA" : "#F2F5F9");
        RightBox.Background = Brush(!local ? "#D9F5EA" : "#F2F5F9");
        Target.Text = $"{what} → {destination}";
        SideState.Text = $"{what}在{(local ? "键盘端" : "接收端")}";
        string shortcut = _activeRules.FunctionKey == 0 ? "" : $"   快捷键 Ctrl + Alt + F{_activeRules.FunctionKey}";
        LiveHelp.Text = (route == Route.Both ? "正在转发整套键鼠。" :
            _activeRules.OnMove ? $"移动实体鼠标 {_activeRules.Distance} 像素可切换键盘。" : "鼠标移动跟随已关闭。") + shortcut;
        _indicators?.Update(Target.Text, true, popup && Overlay.IsChecked == true);
    }

    private void Stop()
    {
        if (_stop == null) return;
        Start.IsEnabled = false;
        _stop.Cancel();
    }

    private async void StartOrStop(object sender, RoutedEventArgs e)
    {
        if (Running) { Stop(); return; }
        if (WindowsSession.Unlocked() == false) { Say("请先解锁本机桌面。", true); return; }
        _lifetime.Unlock();
        bool source = Role == Device.Source;
        HidePeerCode();
        var addressText = source ? RemoteAddress.Text.Trim() : ListenAddress.SelectedItem as string;
        if (!IPAddress.TryParse(addressText, out var ip) || !Lan.Private(ip) || ip.ToString() != addressText)
        {
            Say("请使用有效的局域网 IPv4 地址。", true);
            return;
        }
        if (source && Lan.LocalAddresses().Contains(addressText))
        {
            Say("请填写另一台电脑的地址。", true);
            return;
        }
        string code = source ? SourceCode : _localCode;
        if (!Pairing.Valid(code))
        {
            Say("请核对接收端显示的 24 位配对码。", true);
            return;
        }
        var rules = ReadRules();
        try
        {
            var settings = ReadSettings();
            settings.Save();
            var me = new Hello(Environment.MachineName, Role, settings.Clipboard, source ? rules : null)
            {
                ClipboardFormats = ClipboardFormats.Offer(settings)
            };
            _stop = new CancellationTokenSource();
            RefreshView();
            Say("正在启动…");
            _running = RunAsync(me, ip, code, _stop);
            await _running;
        }
        catch (Exception ex)
        {
            Say("启动失败，" + ex.Message, true);
        }
    }

    private async Task RunAsync(Hello me, IPAddress address, string code, CancellationTokenSource stop)
    {
        string? error = null;
        DesktopClient? client = null;
        try
        {
            bool checkReceiver = me.Device == Device.Receiver;
            await _lifetime.RunAsync(async cycle =>
            {
                if (checkReceiver)
                {
                    await PrepareReceiverAsync(address, cycle);
                    cycle.ThrowIfCancellationRequested();
                    checkReceiver = false;
                    _showLocal = true;
                    RefreshView();
                    Say("正在开启接收…");
                }
                client = new DesktopClient(this, me, stop, cycle);
                var link = new Link(me, address, code, client);
                await Task.Run(() => link.RunAsync(cycle), cycle);
            }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _stop = null;
            stop.Dispose();
            _connected = _showLocal = false;
            Start.IsEnabled = true;
            RefreshView();
            error ??= client?.Failure;
            Say(error == null ? "已停止共享，键鼠由本机控制。" : $"共享已停止，{error}", error != null);
        }
    }
}
