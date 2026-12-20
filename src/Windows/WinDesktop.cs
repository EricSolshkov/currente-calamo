using System.Runtime.InteropServices;

namespace CurrenteCalamo;

internal sealed class WinDesktop : IDesktop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyInput
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Value;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Pixel point);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);
    internal static readonly int InputSize = Marshal.SizeOf<Input>();

    public Desktop Bounds => new(GetSystemMetrics(76), GetSystemMetrics(77),
        Math.Max(1, GetSystemMetrics(78)), Math.Max(1, GetSystemMetrics(79)));
    public Pixel Center => new(GetSystemMetrics(0) / 2, GetSystemMetrics(1) / 2);
    public Pixel Cursor => GetCursorPos(out var p) ? p : Center;

    private static bool SendMouse(uint flags, uint data = 0, int x = 0, int y = 0)
    {
        var input = new Input { Value = new() { Mouse = new() { Flags = flags, X = x, Y = y, Data = data } } };
        return SendInput(1, ref input, InputSize) == 1;
    }

    public bool Warp(Pixel position)
    {
        var b = Bounds;
        var p = b.Clamp(position);
        // Absolute virtual desktop movement avoids applying Windows acceleration twice.
        return SendMouse(0xC001, 0, (int)((p.X - b.X + 0.5) * 65536 / b.Width),
            (int)((p.Y - b.Y + 0.5) * 65536 / b.Height));
    }

    internal static KeyInput BuildKeyInput(Packet packet)
    {
        // Supply the side-specific VK and its scan code for Shift. For other
        // physical keys keep scan-code injection so layout handling is unchanged.
        bool useScan = packet.B is > 0 and <= 0xff
            && packet.A is not (0x13 or 0x2C or KeyMapping.LeftShift or KeyMapping.RightShift);
        return new KeyInput
        {
            VirtualKey = useScan ? (ushort)0 : (ushort)packet.A,
            Scan = (ushort)packet.B,
            Flags = (uint)packet.C | (useScan ? 8u : 0)
        };
    }

    public bool Inject(Packet packet)
    {
        switch (packet.Kind)
        {
            case Op.Key:
                var input = new Input { Type = 1, Value = new() { Key = BuildKeyInput(packet) } };
                return SendInput(1, ref input, InputSize) == 1;
            case Op.Wheel:
                return SendMouse(packet.B == 1 ? 0x1000u : 0x0800u, unchecked((uint)packet.A));
            case Op.Button:
                uint down = packet.A switch { 1 => 2u, 2 => 8u, 3 => 32u, _ => 128u };
                return SendMouse(down << packet.B, packet.A >= 4 ? (uint)(packet.A - 3) : 0);
            default: return false;
        }
    }
}
