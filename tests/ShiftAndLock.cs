using System.Runtime.InteropServices;
using CurrenteCalamo;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapKey(uint code, uint mode);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ToUnicodeEx(uint key, uint scan, byte[] state,
        [Out] char[] text, int length, uint flags, nint layout);

    private static void TestShift()
    {
        var p = new Pair(new());
        p.MoveB(108, 100, 10);
        p.Flush(10);
        var down = new Packet(Op.Key, 0xA1, 0x36, 1);
        var up = down with { C = 2 };
        var a = new Packet(Op.Key, 65, 0x1E);
        Packet[] sequence = [down, a, a with { C = 2 }, up, a, a with { C = 2 }];
        foreach (var key in sequence)
        {
            if (!p.Source.Key(key, false)) throw new InvalidOperationException("key leaked to source");
        }
        p.Flush(11);
        var keys = p.B.Injected;
        Check(keys.Count == 6 && keys[0] == down with { C = 0, D = 1 } && keys[3] == up with { D = 1 },
            "right Shift press and release agree despite different extended flags");
        var right = WinDesktop.BuildKeyInput(keys[0]);
        var release = WinDesktop.BuildKeyInput(keys[3]);
        Check(right.VirtualKey == 0xA1 && right.Scan == 0x36 && right.Flags == 0
            && release.VirtualKey == right.VirtualKey && release.Scan == right.Scan && release.Flags == 2,
            "native right Shift key input is side-specific without an E0 prefix");
        Check(MapKey(right.Scan, 3) == right.VirtualKey && MapKey(right.VirtualKey, 4) == right.Scan,
            "Windows maps the outgoing scan code and right Shift VK to each other");
        // Translate the simulated state using the active layout, without posting
        // keystrokes to the desktop or changing Windows' keyboard state.
        var state = new byte[256];
        var text = new char[8];
        var letters = new List<char>();
        var layout = GetKeyboardLayout(0);
        foreach (var k in keys)
        {
            var input = WinDesktop.BuildKeyInput(k);
            uint vk = input.VirtualKey == 0 ? MapKey(input.Scan, 3) : input.VirtualKey;
            state[vk] = (byte)((input.Flags & 2) == 0 ? 0x80 : 0);
            state[0x10] = (byte)(state[0xA0] | state[0xA1]);
            if (k.A == 65 && k.C == 0 && ToUnicodeEx(vk, input.Scan, state, text, text.Length, 4, layout) == 1)
                letters.Add(text[0]);
        }
        if (letters.Count == 2 && letters[1] == 'a')
            Check(letters[0] == 'A', "Windows translated simulated right Shift+A, release, A into Aa");
        else Console.WriteLine("SKIP - current layout does not map physical A to Latin a");

        keys.Clear();
        p.Source.Key(new(Op.Key, 0x10, 0x2A), false);
        p.Source.Key(new(Op.Key, 0x10, 0x36, 1), false);
        p.Source.Key(new(Op.Key, 0xA0, 0x2A, 2), false);
        p.Flush(12);
        Check(keys.Count == 3 && keys[0].A == 0xA0 && keys[1].A == 0xA1 && keys[2].A == 0xA0,
            "simultaneous generic Shift keys are tracked independently");
        p.MoveA(120, 100, 14);
        p.Flush(14);
        Check(keys.Count == 4 && keys[^1].A == 0xA1 && keys[^1].C == 2,
            "changing focus releases only the remaining right Shift");

        var old = new Pair(new());
        old.Receiver.Receive(new(Op.Focus, (int)Route.Keyboard, 1, -1), 1);
        old.Receiver.Receive(down with { B = 0xE036, D = 1 }, 2);
        old.Receiver.Receive(new(Op.Key, 0x10, 0x36, 2, 1), 3);
        Check(old.B.Injected.Count == 2 && old.B.Injected[0] == down with { C = 0, D = 1 }
            && old.B.Injected[1] == up with { D = 1 }, "receiver handles v1.0 Shift packets and generic break");
        foreach (var modifier in new[] { new Packet(Op.Key, 0xA3, 0x1D, 1), new Packet(Op.Key, 0xA5, 0x38, 1) })
        {
            var native = WinDesktop.BuildKeyInput(KeyMapping.Normalize(modifier));
            Check(native.Flags == 9 && MapKey((uint)(native.Scan | 0xE000), 3) == modifier.A,
                "retain E0 on right modifier " + modifier.A);
        }
        Check(KeyMapping.Normalize(new(Op.Key, 0xA1, 0, 3)) == new Packet(Op.Key, 0xA1, 0x36, 2),
            "right Shift recovers missing scan code");
    }

    private static async Task TestLifetime()
    {
        var session = WindowsSession.Unlocked();
        Console.WriteLine($"Windows reports current desktop unlocked = {session?.ToString() ?? "unknown"}");
        var lifetime = new SharingLifetime();
        using var stop = new CancellationTokenSource();
        int starts = 0, active = 0;
        var firstClosing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondClosing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = lifetime.RunAsync(async token =>
        {
            int start = ++starts;
            if (++active != 1) throw new Exception("overlapping hooks");
            if (start == 2) restarted.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                if (start == 1)
                {
                    firstClosing.SetResult();
                    await releaseFirst.Task;
                }
                --active;
                if (start == 2) secondClosing.SetResult();
            }
        }, stop.Token);
        lifetime.Lock();
        lifetime.Lock();
        await firstClosing.Task;
        Check(lifetime.Paused && starts == 1, "lock cancels active connection without starting a second one");
        lifetime.Unlock();
        Check(starts == 1, "quick unlock waits for input and clipboard cleanup");
        releaseFirst.SetResult();
        await restarted.Task;
        lifetime.Unlock();
        Check(starts == 2 && !lifetime.Paused && active == 1, "unlock reconnects exactly once");
        lifetime.Suspend();
        await secondClosing.Task;
        lifetime.Wake(unlocked: false);
        Check(lifetime.Paused && starts == 2 && active == 0, "locked wake does not restart sharing");
        stop.Cancel();
        try { await run; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        lifetime.Unlock();
        Check(starts == 2 && active == 0, "manual stop while paused wins over unlock");
        lifetime.Suspend();
        lifetime.Lock();
        lifetime.Unlock();
        Check(lifetime.Paused, "unlock notification alone cannot override sleep");
        lifetime.Wake(unlocked: true);
        Check(!lifetime.Paused, "awake and unlocked clears both pause reasons");
    }
}
