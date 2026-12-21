global using System.IO;
global using Trigger = CurrenteCalamo.Trigger;
using CurrenteCalamo;
using System.Net;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static int checks;
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("FAIL - " + reason);
        Console.WriteLine("OK - " + reason);
        checks++;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--check-firewall", var local])
        {
            InspectFirewall(IPAddress.Parse(local));
            return;
        }
        if (args.Contains("--preview"))
        {
            Preview();
            if (args.Contains("--only")) return;
        }
        TestRules();
        TestRouter();
        TestShift();
        TestLifetime().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        TestButtonSafety();
        TestClipboardAndSettings();
        Task.Run(TestClipboardFormats).GetAwaiter().GetResult();
        TestSettingsUpgrade();
        TestFirewall();
        TestNetwork().GetAwaiter().GetResult();
        Console.WriteLine($"PASS - {checks} checks");
    }

    private static void Preview()
    {
        var output = Directory.CreateDirectory(Path.Combine("artifacts", "previews"));
        // The preview dispatcher must not run App.OnStartup or claim the user's live instance.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("/currente-calamo;component/UI/Theme.xaml", UriKind.Relative) });
        var window = new MainWindow(new Settings(), ["192.168.1.27"], true);
        Check(window.Title.StartsWith("游毫越案") && window.Icon != null
            && typeof(App).Assembly.GetName().Name == "currente-calamo", "window title, icon and assembly identity");
        window.LocalName.Text = "DESKTOP-A";
        var surface = (FrameworkElement)window.Content;
        void Capture(string name, int w = 886, int h = 621)
        {
            surface.Measure(new Size(w, h));
            surface.Arrange(new Rect(0, 0, w, h));
            surface.UpdateLayout();
            var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen()) dc.DrawRectangle(window.Background, null, new Rect(0, 0, w, h));
            image.Render(background);
            image.Render(surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(output.FullName, name + ".png"));
            encoder.Save(file);
        }
        Capture("connect");
        window.RulesTab.IsChecked = true;
        Capture("rules");
        window.ClipboardTab.IsChecked = true;
        Check(window.SyncImages.IsChecked == false && window.ImageLimit.Value == 32
            && !window.ImageLimit.IsEnabled && window.ClipMode.SelectedIndex == 0, "images opt in at 32 MiB");
        window.SyncImages.IsChecked = true;
        Check(window.ImageLimit.IsEnabled && window.ClipMode.IsEnabled, "images can be shared without text");
        window.SyncClipboard.IsChecked = true;
        Capture("clipboard");
        window.ConnectionTab.IsChecked = true;
        window.ReceiverRole.IsChecked = true;
        Capture("receiver", 814, 580);
        TestFirewallPrompt(window, name => Capture(name, 814, 580));
        window.Setup.Visibility = Visibility.Collapsed;
        window.LivePanel.Visibility = Visibility.Visible;
        window.SourceName.Text = "DESKTOP-A";
        window.ReceiverName.Text = "DESKTOP-B";
        window.SourceHint.Text = "键盘端";
        window.ReceiverHint.Text = "接收端 · 本机";
        window.Target.Text = "键盘 → DESKTOP-B";
        window.LiveHelp.Text = "移动实体鼠标 6 像素可切换键盘。   快捷键 Ctrl + Alt + F10";
        window.LiveClip.Text = "剪贴板已开启双向同步";
        Capture("layout");
        window.Close();
        Check(true, "WPF generated setup, rules, clipboard and compact receiver views");
    }

    private static void TestRules()
    {
        var gesture = new Gestures();
        Check(!gesture.Moved(2, 1, 6, 10) && !gesture.Moved(-2, -1, 6, 20), "jitter cancels out");
        Check(!gesture.Moved(4, 0, 6, 100) && !gesture.Moved(3, 0, 6, 400)
            && gesture.Moved(3, 0, 6, 420), "move window and pixel threshold");
        var rules = new Rules();
        Check(rules.Decide(Route.Local, Device.Receiver, Trigger.Wheel) == Route.Local
            && rules.Decide(Route.Local, Device.Receiver, Trigger.Click) == Route.Local,
            "click and wheel disabled by default");
        rules = rules with { OnMove = false, OnClick = true, OnWheel = true };
        Check(rules.Decide(Route.Local, Device.Receiver, Trigger.Move) == Route.Local
            && rules.Decide(Route.Local, Device.Receiver, Trigger.Click) == Route.Keyboard
            && rules.Decide(Route.Keyboard, Device.Source, Trigger.Wheel) == Route.Local,
            "independent click, wheel and motion configuration");
        Check(rules.Decide(Route.Both, Device.Source, Trigger.Move) == Route.Both
            && rules.Decide(Route.Both, Device.Source, Trigger.Shortcut) == Route.Local,
            "software switch does not immediately bounce");
        var b = new Desktop(-1920, -440, 3840, 1520);
        foreach (Edge edge in new[] { Edge.Left, Edge.Right, Edge.Top, Edge.Bottom })
        {
            var n = b.Entry(edge, 32768);
            Check(!b.At(n, edge) && Math.Abs(b.Offset(n, edge) - 32768) < 30, "virtual desktop offset " + edge);
        }
        Check(WinDesktop.InputSize == (Environment.Is64BitProcess ? 40 : 28), "native INPUT structure layout");
        Check(new WinDesktop().Bounds.Width > 0, "read native virtual screen dimensions");
    }

    private sealed class Screen : IDesktop
    {
        public Desktop Bounds { get; init; } = new(0, 0, 1920, 1080);
        public Pixel Center => new(960, 540);
        public Pixel Cursor { get; set; } = new(100, 100);
        public readonly List<Packet> Injected = [];
        public bool Warp(Pixel p) { Cursor = p; return true; }
        public bool Inject(Packet p) { Injected.Add(p); return true; }
    }

    private sealed class Pair
    {
        public Screen A = new(), B = new() { Bounds = new(0, 0, 1280, 720) };
        public RoutingSession Source, Receiver;
        public Queue<Packet> FromA = new(), FromB = new();
        public bool Stopped;
        public Pair(Rules rules)
        {
            Source = new(Device.Source, rules, A, p => { p.Validate(); FromA.Enqueue(p); return true; },
                _ => { }, () => Stopped = true, () => throw new Exception("A disconnected"));
            Receiver = new(Device.Receiver, rules, B, p => { p.Validate(); FromB.Enqueue(p); return true; },
                _ => { }, () => Stopped = true, () => throw new Exception("B disconnected"));
        }
        public void Flush(long now)
        {
            while (FromB.TryDequeue(out var p)) Source.Receive(p, now);
            while (FromA.TryDequeue(out var p)) Receiver.Receive(p, now);
        }
        public void MoveA(int x, int y, long now)
        {
            Pixel p = new(x, y);
            if (!Source.Pointer(new(Op.Move), p, false, now)) A.Cursor = p;
        }
        public void MoveB(int x, int y, long now, bool injected = false)
        {
            Pixel p = new(x, y);
            if (!Receiver.Pointer(new(Op.Move), p, injected, now)) B.Cursor = p;
        }
        public void Chord(int key)
        {
            Source.Key(new(Op.Key, 0xA3, 0x1D, 1), false);
            Source.Key(new(Op.Key, 0xA5, 0x38, 1), false);
            Source.Key(new(Op.Key, key), false);
            Source.Key(new(Op.Key, key, 0, 2), false);
            Source.Key(new(Op.Key, 0xA5, 0x38, 3), false);
            Source.Key(new(Op.Key, 0xA3, 0x1D, 3), false);
        }
    }

    private static void TestRouter()
    {
        var p = new Pair(new());
        p.MoveB(540, 300, 10, true);
        p.MoveB(542, 300, 20);
        Check(p.FromB.Count == 0, "injected motion cannot claim focus or seed false movement");
        p.MoveB(546, 300, 30);
        var claim = p.FromB.Peek();
        p.Flush(30);
        Check(p.Source.Route == Route.Keyboard && p.Receiver.Route == Route.Keyboard, "B physical mouse acquires keyboard");
        Check(!p.Source.Key(new(Op.Key, 65), true) && p.FromA.Count == 0, "ignore injected keyboard");
        Check(p.Source.Key(new(Op.Key, 65, 30), false) && p.Source.Key(new(Op.Key, 65, 30, 2), false), "forward press and release, consume on A");
        p.Flush(50);
        Check(p.B.Injected.Count == 2 && p.B.Injected[1].C == 2, "B receives a complete keystroke");
        p.Source.Key(new(Op.Key, 0xA2, 29), false);
        p.Flush(60);
        p.MoveA(106, 100, 70);
        p.Flush(70);
        Check(p.B.Injected[^1].C == 2 && p.B.Injected[^1].A == 0xA2 && p.Receiver.Route == Route.Local,
            "A motion returns keyboard and releases remote Ctrl");
        Check(p.Source.Key(new(Op.Key, 0xA2, 29, 2), false), "suppress orphan key release on A");
        p.Source.Receive(claim, 80);
        Check(p.Source.Route == Route.Local, "ignore out-of-date claims");
        p.Chord(0x79);
        p.Flush(90);
        Check(p.Source.Route == Route.Both && p.Receiver.Route == Route.Both, "Ctrl+Alt+F10 switches both peripherals");
        p.MoveA(970, 545, 100);
        p.MoveA(970, 545, 101);
        p.Flush(102);
        Check(p.B.Cursor == new Pixel(566, 310) && p.A.Cursor == p.A.Center, "suppressed local cursor and remote deltas");
        p.Source.Pointer(new(Op.Wheel, -120), p.A.Cursor, false, 110);
        p.Source.Pointer(new(Op.Button, 4, 0), p.A.Cursor, false, 111);
        p.Source.Key(new(Op.Key, 0xA0, 42), false);
        p.Flush(120);
        Check(p.B.Injected[^3].Kind == Op.Wheel && p.B.Injected[^2].A == 4, "wheel and side button delivery");
        p.Source.Close();
        p.Receiver.Close();
        Check(p.B.Injected[^1].Kind == Op.Button && p.B.Injected[^1].B == 1 &&
            p.B.Injected[^2].C == 2 && p.A.Cursor == new Pixel(106, 100), "disconnect releases all inputs and restores A pointer");
        var emergency = new Pair(new());
        emergency.Chord(0x24);
        Check(emergency.Stopped, "emergency stop with right Ctrl and Alt");
        var keyboardOnly = new Pair(new() { FunctionKey = 9, Shortcut = ShortcutAction.Keyboard });
        keyboardOnly.Chord(0x78);
        Check(keyboardOnly.Source.Route == Route.Keyboard, "custom shortcut action");
    }

    private static void TestButtonSafety()
    {
        var p = new Pair(new() { Exit = Edge.Right });
        p.Source.Pointer(new(Op.Button, 1), p.A.Cursor, false, 0);
        p.MoveA(1919, 540, 10);
        p.Source.Tick(600);
        p.Source.Pointer(new(Op.Button, 1, 1), p.A.Cursor, false, 601);
        Check(p.FromA.Count == 0, "do not switch while dragging");
        p.MoveA(1919, 540, 610);
        p.Source.Tick(700);
        Check(p.FromA.Count == 0, "edge wait prevents accidental crossing");
        p.MoveA(1900, 540, 710);
        p.Source.Tick(1200);
        Check(p.FromA.Count == 0, "leaving edge cancels timer");
        p.MoveA(1919, 540, 1300);
        p.Source.Tick(1551);
        p.Flush(1552);
        Check(p.Receiver.Route == Route.Both && p.B.Cursor == new Pixel(12, 360), "edge crosses to B at proportional height");
        p.MoveA(940, 540, 2000);
        p.Flush(2010);
        p.Receiver.Tick(2300);
        p.Flush(2300);
        Check(p.Source.Route == Route.Local && p.A.Cursor == new Pixel(1907, 540), "opposite edge returns focus and pointer");
    }

    private static void TestSettingsUpgrade()
    {
        var root = Directory.CreateTempSubdirectory("currente-calamo-");
        try
        {
            var previous = root.CreateSubdirectory("CrossDeviceCursor");
            var path = Path.Combine(previous.FullName, "settings.json");
            var original = new Settings { Address = "192.168.1.27", SavedPeerCode = Settings.Protect(Pairing.Generate()) };
            var json = System.Text.Json.JsonSerializer.Serialize(original);
            File.WriteAllText(path, json);
            Check(Settings.Load(root.FullName) == original, "first launch reads existing settings");

            File.WriteAllText(path, """{"Clipboard":true}""");
            Check(Settings.Load(root.FullName) is { Clipboard: true, ClipboardImages: false, ImageLimitMiB: 32 },
                "upgrading text sharing never enables image sharing");
            File.WriteAllText(path, json);
            var updated = original with { Address = "192.168.1.28", ClipboardImages = true, ImageLimitMiB = 64 };
            updated.Save(root.FullName);
            Check(Settings.Load(root.FullName) == updated && File.ReadAllText(path) == json,
                "save and reload under the new name without overwriting old settings");
            (updated with { ImageLimitMiB = int.MaxValue }).Save(root.FullName);
            Check(Settings.Load(root.FullName) == updated with { ImageLimitMiB = 32 },
                "invalid image limit falls back without resetting other settings");
            File.Delete(Path.Combine(root.FullName, "currente-calamo", "settings.json"));
            Check(Settings.Load(root.FullName) == new Settings(), "reset does not restore old pairing data");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void TestClipboardAndSettings()
    {
        var immediate = new ClipboardTiming(Device.Source, false);
        Check(immediate.Copied() && !immediate.Switched(Route.Keyboard) && immediate.Copied(),
            "continuous clipboard sends changes once");
        var delayed = new ClipboardTiming(Device.Receiver, true);
        Check(!delayed.Copied() && !delayed.Switched(Route.Keyboard) && !delayed.Switched(Route.Local),
            "skip clipboard copied before keyboard reached receiver");
        Check(!delayed.Switched(Route.Keyboard) && !delayed.Copied() && !delayed.Switched(Route.Both)
            && delayed.Switched(Route.Local) && !delayed.Switched(Route.Local),
            "deferred clipboard follows a real change of keyboard target");
        string code = Pairing.Generate();
        Check(Pairing.Valid(code) && Pairing.Normalize(Pairing.Display(code).ToLowerInvariant()) == code, "pairing code normalization");
        var encrypted = Settings.Protect(code);
        Check(!encrypted.Contains(code) && Settings.Reveal(encrypted) == code, "DPAPI current-user round trip");
        Check(TextCodec.Eligible("跨设备！\nClipboard") && !TextCodec.Eligible(Pairing.Display(code))
            && !TextCodec.Eligible(new string('文', 100000)), "Unicode text, pairing code and size filter");
        Check(Lan.Private(IPAddress.Parse("192.168.1.2")) && Lan.Private(IPAddress.Parse("172.31.9.10"))
            && !Lan.Private(IPAddress.Parse("172.32.0.1")) && !Lan.Private(IPAddress.Parse("8.8.8.8")),
            "LAN address restriction");
    }
}
