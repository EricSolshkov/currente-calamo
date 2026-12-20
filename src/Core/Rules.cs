namespace CurrenteCalamo;

internal enum Route { Local, Keyboard, Both }
internal enum Edge { Off, Left, Right, Top, Bottom }
internal enum Trigger { Move, Click, Wheel, Shortcut, Boundary }
internal enum Device { Source, Receiver }
internal enum ShortcutAction { Both, Keyboard }

internal sealed record Rules
{
    public bool OnMove { get; init; } = true;
    public bool OnClick { get; init; }
    public bool OnWheel { get; init; }
    public int Distance { get; init; } = 6;
    public Edge Exit { get; init; } = Edge.Off;
    public int Dwell { get; init; } = 250;
    public int FunctionKey { get; init; } = 10;
    public ShortcutAction Shortcut { get; init; } = ShortcutAction.Both;

    public bool IsValid => Enum.IsDefined(Exit) && Enum.IsDefined(Shortcut)
        && Distance is >= 1 and <= 50 && Dwell is >= 100 and <= 1000
        && FunctionKey is >= 0 and <= 12;

    public bool Enabled(Trigger trigger) => trigger switch
    {
        Trigger.Move => OnMove,
        Trigger.Click => OnClick,
        Trigger.Wheel => OnWheel,
        Trigger.Boundary => Exit != Edge.Off,
        Trigger.Shortcut => FunctionKey > 0,
        _ => false
    };

    // Only the keyboard source commits a change. The receiver sends requests.
    public Route Decide(Route current, Device origin, Trigger trigger)
    {
        if (!Enabled(trigger)) return current;
        return trigger switch
        {
            Trigger.Shortcut when origin == Device.Source =>
                current != Route.Local ? Route.Local :
                Shortcut == ShortcutAction.Both ? Route.Both : Route.Keyboard,
            Trigger.Boundary when origin == Device.Source && current == Route.Local => Route.Both,
            Trigger.Boundary when origin == Device.Receiver && current == Route.Both => Route.Local,
            Trigger.Move or Trigger.Click or Trigger.Wheel when origin == Device.Receiver => Route.Keyboard,
            Trigger.Move or Trigger.Click or Trigger.Wheel when current == Route.Keyboard => Route.Local,
            _ => current
        };
    }
}

internal readonly record struct Pixel(int X, int Y);
internal readonly record struct Desktop(int X, int Y, int Width, int Height)
{
    public int Right => X + Width - 1;
    public int Bottom => Y + Height - 1;
    public Pixel Clamp(Pixel p) => new(Math.Clamp(p.X, X, Right), Math.Clamp(p.Y, Y, Bottom));
    public bool At(Pixel p, Edge edge) => edge switch
    {
        Edge.Left => p.X <= X, Edge.Right => p.X >= Right,
        Edge.Top => p.Y <= Y, Edge.Bottom => p.Y >= Bottom, _ => false
    };

    public static Edge Opposite(Edge edge) => edge switch
    {
        Edge.Left => Edge.Right, Edge.Right => Edge.Left,
        Edge.Top => Edge.Bottom, Edge.Bottom => Edge.Top, _ => Edge.Off
    };

    // A normalized point along the seam preserves position across unequal screens.
    public int Offset(Pixel p, Edge e)
    {
        bool vertical = e is Edge.Left or Edge.Right;
        double t = vertical ? (p.Y - Y) / (double)Math.Max(1, Height - 1)
                            : (p.X - X) / (double)Math.Max(1, Width - 1);
        return (int)Math.Round(Math.Clamp(t, 0, 1) * 65535);
    }

    public Pixel Entry(Edge e, int offset)
    {
        double t = Math.Clamp(offset, 0, 65535) / 65535.0;
        int x = X + (int)Math.Round(t * (Width - 1));
        int y = Y + (int)Math.Round(t * (Height - 1));
        return Clamp(e switch
        {
            Edge.Left => new(X + 12, y), Edge.Right => new(Right - 12, y),
            Edge.Top => new(x, Y + 12), Edge.Bottom => new(x, Bottom - 12),
            _ => new(x, y)
        });
    }
}

internal sealed class Gestures
{
    private long _start;
    private long? _atEdge;
    private int _dx, _dy;

    public void Reset()
    {
        _start = 0;
        _dx = _dy = 0;
        _atEdge = null;
    }

    public bool Moved(int dx, int dy, int pixels, long now)
    {
        if (now - _start > 250 || (_dx == 0 && _dy == 0))
        {
            _start = now;
            _dx = _dy = 0;
        }
        _dx += dx;
        _dy += dy;
        if ((long)_dx * _dx + (long)_dy * _dy < pixels * pixels) return false;
        _dx = _dy = 0;
        return true;
    }

    public void ObserveEdge(bool atEdge, long now)
    {
        if (atEdge) _atEdge ??= now;
        else _atEdge = null;
    }

    public bool Dwelled(int milliseconds, long now)
    {
        if (!_atEdge.HasValue || now - _atEdge.Value < milliseconds) return false;
        _atEdge = null;
        return true;
    }
}
