using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace CurrenteCalamo;

internal sealed class ClipboardTiming(Device device, bool onSwitch)
{
    private bool _here = device == Device.Source;
    private bool _changed;

    public bool Copied()
    {
        _changed = _here;
        return !onSwitch;
    }

    public bool Switched(Route route)
    {
        bool here = (device == Device.Source) == (route == Route.Local);
        if (here == _here) return false;
        bool send = onSwitch && _here && _changed;
        _here = here;
        _changed = false;
        return send;
    }
}

internal sealed class TextClipboard : IDisposable
{
    private const uint UnicodeText = 13;
    private const int ClipboardUpdate = 0x031D;
    private readonly HwndSource _source;
    private readonly ClipboardTiming _timing;
    private readonly Func<Packet, bool> _send;
    private readonly Action<string> _status;
    private readonly uint _marker = RegisterClipboardFormat(App.ProductId + ".Received");
    private readonly uint[] _excluded =
    [
        RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"),
        RegisterClipboardFormat("CanIncludeInClipboardHistory"),
        RegisterClipboardFormat("CanUploadToCloudClipboard")
    ];
    private bool _closed;
    private int _operation;

    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint count);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);

    public TextClipboard(HwndSource source, Device device, bool onSwitch, Func<Packet, bool> send, Action<string> status)
    {
        _source = source;
        _timing = new(device, onSwitch);
        _send = send;
        _status = status;
        if (_marker == 0 || !AddClipboardFormatListener(source.Handle))
            throw new InvalidOperationException("无法监听剪贴板");
        source.AddHook(WindowMessage);
    }

    private nint WindowMessage(nint hwnd, int message, nint w, nint l, ref bool handled)
    {
        if (message == ClipboardUpdate && !_closed && _timing.Copied()) _ = TransferAsync(null);
        return 0;
    }

    public void Receive(string text) => _ = TransferAsync(text);

    public void FocusChanged(Route route)
    {
        if (_timing.Switched(route)) _ = TransferAsync(null);
    }

    internal static bool Eligible(string? text) => !string.IsNullOrEmpty(text)
        && !text.Contains('\0') && Encoding.UTF8.GetByteCount(text) <= Packet.MaxText
        && !Pairing.Valid(Pairing.Normalize(text));

    private async Task TransferAsync(string? incoming)
    {
        int op = ++_operation;
        for (int i = 0; i < 6 && !_closed && op == _operation; i++)
        {
            if (OpenClipboard(_source.Handle))
            {
                try
                {
                    if (incoming == null)
                    {
                        if (!IsClipboardFormatAvailable(UnicodeText) || IsClipboardFormatAvailable(_marker)
                            || _excluded.Any(IsClipboardFormatAvailable)) return;
                        string? text = Read();
                        if (Eligible(text) && _send(new(Op.Text, Text: text)))
                            _status("已发出文本");
                        else _status("已跳过空白、超长或受保护的内容");
                    }
                    else if (Eligible(incoming))
                    {
                        _status(Write(incoming) ? "已收到文本" : "无法写入剪贴板");
                    }
                }
                finally { CloseClipboard(); }
                return;
            }
            await Task.Delay(35);
        }
        if (!_closed && op == _operation) _status("剪贴板正忙，已跳过本次同步");
    }

    private static string? Read()
    {
        nint memory = GetClipboardData(UnicodeText);
        nuint length = GlobalSize(memory);
        if (length < 2 || length > (Packet.MaxText + 1) * 2) return null;
        nint pointer = GlobalLock(memory);
        if (pointer == 0) return null;
        try
        {
            string? text = Marshal.PtrToStringUni(pointer, (int)length / 2);
            int end = text?.IndexOf('\0') ?? -1;
            return end >= 0 ? text![..end] : null;
        }
        finally { GlobalUnlock(memory); }
    }

    private bool Write(string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
        nint memory = GlobalAlloc(0x42, (nuint)bytes.Length);
        nint tag = GlobalAlloc(0x42, 4);
        try
        {
            if (memory == 0 || tag == 0) return false;
            nint target = GlobalLock(memory);
            if (target == 0) return false;
            try { Marshal.Copy(bytes, 0, target, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (!EmptyClipboard() || SetClipboardData(UnicodeText, memory) == 0) return false;
            memory = 0; // Windows now owns the buffer.
            if (SetClipboardData(_marker, tag) == 0) return false;
            tag = 0;
            return true;
        }
        finally
        {
            if (memory != 0) GlobalFree(memory);
            if (tag != 0) GlobalFree(tag);
        }
    }

    public void Dispose()
    {
        _closed = true;
        RemoveClipboardFormatListener(_source.Handle);
        _source.RemoveHook(WindowMessage);
    }
}
