using System.Windows.Interop;

namespace CurrenteCalamo;

public partial class MainWindow
{
    private sealed class DesktopClient(MainWindow view, Hello me, CancellationTokenSource stop,
        CancellationToken cycle) : ILinkClient
    {
        private InputThread? _input;
        private ClipboardService? _clipboard;
        public string? Failure { get; private set; }

        public void Status(string detail) => view.Dispatcher.InvokeAsync(() =>
        {
            if (!cycle.IsCancellationRequested && view._stop == stop && !view._connected) view.Say(detail);
        });

        public async Task OpenAsync(Hello peer, Func<Packet, bool> send, Action abort, ClipboardTransfer? clipboard)
        {
            Rules rules = me.Rules ?? peer.Rules!;
            void StopSharing()
            {
                abort();
                _ = stop.CancelAsync();
            }
            void LostInput()
            {
                abort();
                // The secure desktop can reject input just before SessionLock is delivered.
                view.Dispatcher.InvokeAsync(() =>
                {
                    if (cycle.IsCancellationRequested || view._stop != stop) return;
                    if (WindowsSession.Unlocked() == false)
                    {
                        view.HandleSession(Microsoft.Win32.SessionSwitchReason.SessionLock);
                        return;
                    }
                    Failure = "无法向当前窗口发送输入，请检查权限或返回普通桌面。";
                    view.Stop();
                });
            }
            void Changed(Route route) => view.Dispatcher.InvokeAsync(() =>
            {
                if (!cycle.IsCancellationRequested && view._connected && view._stop == stop)
                {
                    _clipboard?.FocusChanged(route);
                    view.SetTarget(route, true);
                }
            });
            cycle.ThrowIfCancellationRequested();
            if (WindowsSession.Unlocked() == false)
            {
                await view.Dispatcher.InvokeAsync(() =>
                {
                    if (!cycle.IsCancellationRequested && WindowsSession.Unlocked() == false)
                        view.HandleSession(Microsoft.Win32.SessionSwitchReason.SessionLock);
                });
                cycle.ThrowIfCancellationRequested();
            }
            _input = new InputThread(LostInput);
            await _input.StartAsync(desktop =>
                new RoutingSession(me.Device, rules, desktop, send, Changed, StopSharing, LostInput));
            await view.Dispatcher.InvokeAsync(() =>
            {
                cycle.ThrowIfCancellationRequested();
                if (clipboard != null || (peer.ClipboardFormats == null && me.Clipboard && peer.Clipboard))
                {
                    var source = (HwndSource)HwndSource.FromVisual(view);
                    _clipboard = new ClipboardService(source, me.Device, view.ClipMode.SelectedIndex == 1,
                        clipboard, send, message =>
                        {
                            view.ClipStatus.Text = $"{message}  ·  {DateTime.Now:HH:mm:ss}";
                            view.LiveClip.Text = _clipboard?.Disconnected == true ? "剪贴板连接中断" :
                                $"双向共享{_clipboard?.Description}  ·  {message}";
                        }, cycle);
                }
                view._peerName = peer.Name;
                view._connected = true;
                view._showLocal = false;
                view._activeRules = rules;
                if (me.Device == Device.Receiver)
                {
                    view._savedLocalRules = view.ReadRules();
                    view.ShowRules(rules);
                }
                view.RefreshView();
                view.LiveClip.Text = _clipboard != null ? $"双向共享{_clipboard.Description}" :
                    me.ClipboardFormats is { Count: > 0 } ? "双方未开启相同的共享类型" : "本机未开启剪贴板共享";
                view.ClipStatus.Text = view.LiveClip.Text;
                view.Say("按 Ctrl + Alt + Home 可立即停止两端共享。");
                view.SetTarget(Route.Local, true);
            });
        }

        public async Task ReceiveAsync(Packet packet)
        {
            cycle.ThrowIfCancellationRequested();
            if (packet.Kind == Op.Text)
            {
                if (_clipboard is not { Legacy: true }) throw new InvalidDataException("未启用旧版文本同步");
                _clipboard.ReceiveLegacy(packet.Text!);
            }
            else await _input!.ReceiveAsync(packet);
        }

        public async Task CloseAsync()
        {
            if (_input != null) await _input.StopAsync();
            _input = null;
            await view.Dispatcher.InvokeAsync(() =>
            {
                _clipboard?.Dispose();
                _clipboard = null;
                bool connected = view._connected;
                if (view._savedLocalRules != null)
                {
                    view.ShowRules(view._savedLocalRules);
                    view._savedLocalRules = null;
                }
                view._connected = false;
                view.RefreshView();
                if (connected && !view._lifetime.Paused)
                    view._indicators?.Update("已断开 · 键鼠回到本机", !stop.IsCancellationRequested, view.Overlay.IsChecked == true);
            });
        }
    }
}
