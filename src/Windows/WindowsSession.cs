using System.Runtime.InteropServices;

namespace CurrenteCalamo;

internal static class WindowsSession
{
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool Query(nint server, int session, int infoClass, out nint buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);

    // Check only our own Windows session after sleep or a console reconnect.
    // The WTSINFOEX_LEVEL1 union is 8-byte aligned in WTSINFOEXW.
    internal static bool? Unlocked()
    {
        const int currentSession = -1, sessionInfoEx = 25;
        if (!Query(0, currentSession, sessionInfoEx, out var buffer, out int bytes)) return null;
        try
        {
            if (bytes < 20 || Marshal.ReadInt32(buffer) != 1) return null;
            const int active = 0, unlocked = 1;
            return Marshal.ReadInt32(buffer, 12) == active && Marshal.ReadInt32(buffer, 16) == unlocked;
        }
        finally { WTSFreeMemory(buffer); }
    }
}
