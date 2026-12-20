using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace CurrenteCalamo;

internal sealed class InputThread
{
    private delegate nint Hook(int code, nuint message, nint data);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetHook(int type, Hook callback, nint module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint message, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? module);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInfo
    {
        public int VirtualKey, Scan, Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInfo
    {
        public Pixel Point;
        public uint Data;
        public int Flags, Time;
        public nuint Extra;
    }

    private readonly TaskCompletionSource<Dispatcher> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _failure;
    private readonly Hook _keyboard, _mouse;
    private RoutingSession? _session;

    public InputThread(Action failure)
    {
        _failure = failure;
        _keyboard = Keyboard;
        _mouse = Mouse;
    }

    internal Task StartAsync(Func<IDesktop, RoutingSession> create)
    {
        var thread = new Thread(() => Run(create)) { IsBackground = true, Name = $"{App.ProductId} input" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return _ready.Task;
    }

    private void Run(Func<IDesktop, RoutingSession> create)
    {
        nint keyHook = 0, mouseHook = 0;
        try
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _session = create(new WinDesktop());
            nint module = GetModuleHandle(null);
            keyHook = SetHook(13, _keyboard, module, 0);
            if (keyHook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            mouseHook = SetHook(14, _mouse, module, 0);
            if (mouseHook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += (_, _) => _session.Tick(Environment.TickCount64);
            timer.Start();
            _ready.TrySetResult(dispatcher);
            Dispatcher.Run();
            timer.Stop();
        }
        catch (Exception ex)
        {
            if (!_ready.TrySetException(ex)) _failure();
        }
        finally
        {
            if (keyHook != 0) UnhookWindowsHookEx(keyHook);
            if (mouseHook != 0) UnhookWindowsHookEx(mouseHook);
            _session?.Close();
            _done.TrySetResult();
        }
    }

    public async Task ReceiveAsync(Packet packet)
    {
        var dispatcher = await _ready.Task;
        await dispatcher.InvokeAsync(() => _session?.Receive(packet, Environment.TickCount64));
    }

    public async Task StopAsync()
    {
        if (_ready.Task.IsCompletedSuccessfully)
            _ready.Task.Result.BeginInvokeShutdown(DispatcherPriority.Send);
        await _done.Task;
    }

    private nint Keyboard(int code, nuint message, nint data)
    {
        try
        {
            if (code >= 0)
            {
                var k = Marshal.PtrToStructure<KeyInfo>(data);
                int flags = (k.Flags & 1) | ((k.Flags & 0x80) >> 6);
                if (k.VirtualKey is > 0 and < 255 &&
                    _session!.Key(new(Op.Key, k.VirtualKey, k.Scan & 0xffff, flags), (k.Flags & 0x10) != 0))
                    return 1;
            }
        }
        catch { _failure(); } // Never let managed exceptions escape a Windows callback.
        return CallNextHookEx(0, code, message, data);
    }

    private nint Mouse(int code, nuint message, nint data)
    {
        try
        {
            if (code >= 0)
            {
                var m = Marshal.PtrToStructure<MouseInfo>(data);
                int high = (short)(m.Data >> 16);
                Packet? packet = message switch
                {
                    0x200 => new(Op.Move),
                    0x201 or 0x202 => new(Op.Button, 1, (int)message - 0x201),
                    0x204 or 0x205 => new(Op.Button, 2, (int)message - 0x204),
                    0x207 or 0x208 => new(Op.Button, 3, (int)message - 0x207),
                    0x20B or 0x20C when high is 1 or 2 => new(Op.Button, high + 3, (int)message - 0x20B),
                    0x20A or 0x20E => new(Op.Wheel, high, message == 0x20E ? 1 : 0),
                    _ => null
                };
                if (packet.HasValue &&
                    _session!.Pointer(packet.Value, m.Point, (m.Flags & 1) != 0, Environment.TickCount64))
                    return 1;
            }
        }
        catch { _failure(); }
        return CallNextHookEx(0, code, message, data);
    }
}
