namespace CurrenteCalamo;

internal static class KeyMapping
{
    private const int Shift = 0x10;
    public const int LeftShift = 0xA0, RightShift = 0xA1;
    private const int LeftScan = 0x2A, RightScan = 0x36;

    // A driver may report LLKHF_EXTENDED for right Shift. Unlike right Ctrl/Alt,
    // Shift has two distinct single-byte scan codes. E0 36 isn't a right Shift.
    // Normalize before tracking both directions, including packets from v1.0.
    public static Packet Normalize(Packet key)
    {
        if (key.A is not (Shift or LeftShift or RightShift)) return key;
        bool right = key.A == RightShift || (key.B & 0x7f) == RightScan;
        return key with
        {
            A = right ? RightShift : LeftShift,
            B = right ? RightScan : LeftScan,
            C = key.C & 2
        };
    }
}
