using System.Runtime.InteropServices;

namespace CurrenteCalamo;

internal static class NativeClipboard
{
    internal static readonly uint Marker = RegisterClipboardFormat(App.ProductId + ".Received");
    private static readonly uint[] Excluded =
    [
        RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"),
        RegisterClipboardFormat("CanIncludeInClipboardHistory"),
        RegisterClipboardFormat("CanUploadToCloudClipboard")
    ];

    [DllImport("user32.dll")] internal static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] internal static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint count);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);

    public static bool Received() => IsClipboardFormatAvailable(Marker);
    public static bool ExcludedCopy() => Received()
        || Excluded.Any(IsClipboardFormatAvailable) || IsClipboardFormatAvailable(15); // CF_HDROP

    public static byte[]? Read(uint format, int maxBytes)
    {
        if (!IsClipboardFormatAvailable(format)) return null;
        return ReadBuffer(GetClipboardData(format), maxBytes);
    }

    internal static byte[]? ReadBuffer(nint memory, int maxBytes)
    {
        if (memory == 0) return null;
        nuint length = GlobalSize(memory);
        if (length == 0) return null;
        if (length > (nuint)maxBytes) throw new ClipboardSizeException();
        nint pointer = GlobalLock(memory);
        if (pointer == 0) return null;
        try
        {
            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)length);
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(memory); }
    }

    // Prepare every handle before opening or emptying the user's clipboard.
    internal sealed class Prepared : IDisposable
    {
        private readonly List<(uint Format, nint Memory)> _handles = [];

        public nint Add(NativeData data)
        {
            nint memory = GlobalAlloc(0x42, (nuint)data.Bytes.Length);
            if (memory == 0) throw new IOException();
            _handles.Add((data.Format, memory));
            nint target = GlobalLock(memory);
            if (target == 0) throw new IOException();
            try { Marshal.Copy(data.Bytes, 0, target, data.Bytes.Length); }
            finally { GlobalUnlock(memory); }
            return memory;
        }

        public bool Commit()
        {
            if (_handles.Count < 2 || !EmptyClipboard()) return false;
            for (int i = 0; i < _handles.Count; i++)
            {
                var (format, memory) = _handles[i];
                if (SetClipboardData(format, memory) == 0) return false;
                _handles[i] = (format, 0); // Windows now owns this buffer.
            }
            return true;
        }

        public void Dispose()
        {
            foreach (var (_, memory) in _handles)
                if (memory != 0) GlobalFree(memory);
            _handles.Clear();
        }
    }
}
