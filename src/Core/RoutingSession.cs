namespace CurrenteCalamo;

internal interface IDesktop
{
    Desktop Bounds { get; }
    Pixel Center { get; }
    Pixel Cursor { get; }
    bool Warp(Pixel position);
    bool Inject(Packet packet);
}

// Confined to the input dispatcher. No network I/O, blocking calls or disk writes here.
internal sealed class RoutingSession
{
    private enum Owner { Local, Peer, Swallow }
    private readonly Device _device;
    private readonly Rules _rules;
    private readonly IDesktop _desktop;
    private readonly Func<Packet, bool> _send;
    private readonly Action<Route> _changed;
    private readonly Action _stop;
    private readonly Action _lost;
    private readonly Gestures _gesture = new();
    private readonly Dictionary<int, Owner> _keys = new();
    private readonly Dictionary<int, Owner> _buttons = new();
    private readonly Dictionary<int, Packet> _injectedKeys = new();
    private readonly HashSet<int> _injectedButtons = new();
    private long _edgeCooldown, _nextRequest;
    private Pixel _restore, _last;
    private bool _closed;
    public Route Route { get; private set; }
    public int Generation { get; private set; }

    public RoutingSession(Device device, Rules rules, IDesktop desktop, Func<Packet, bool> send,
        Action<Route> changed, Action stop, Action lost)
    {
        _device = device;
        _rules = rules;
        _desktop = desktop;
        _send = send;
        _changed = changed;
        _stop = stop;
        _lost = lost;
        _last = desktop.Cursor;
    }

    private bool Forward(Packet packet)
    {
        if (!_closed && _send(packet with { D = Generation })) return true;
        // A transport close (including a peer locking) should allow Link to retry.
        // The session queue has already signalled cancellation to the pump.
        Close();
        return false;
    }

    private bool Pressed(int left, int right) => _keys.ContainsKey(left) || _keys.ContainsKey(right)
        || _keys.ContainsKey(left | 256) || _keys.ContainsKey(right | 256);
    private static int KeyId(Packet key) => key.A | ((key.C & 1) << 8);

    // C bit 0 = extended, bit 1 = up. A true return consumes the physical event.
    public bool Key(Packet key, bool injected)
    {
        if (_closed || injected) return false;
        key = KeyMapping.Normalize(key);
        bool up = (key.C & 2) != 0;
        int id = KeyId(key);
        if (up)
        {
            if (!_keys.Remove(id, out var owner)) return false;
            if (owner == Owner.Peer) Forward(key);
            return owner != Owner.Local;
        }
        if (_keys.TryGetValue(id, out var held))
        {
            if (held == Owner.Peer) Forward(key);
            return held != Owner.Local;
        }

        _gesture.Reset();
        if (Pressed(0xA2, 0xA3) && Pressed(0xA4, 0xA5))
        {
            if (key.A == 0x24) // Ctrl + Alt + Home is reserved on both machines.
            {
                _keys[id] = Owner.Swallow;
                _stop();
                return true;
            }
            if (_device == Device.Source && _rules.FunctionKey > 0 && key.A == 0x6F + _rules.FunctionKey)
            {
                _keys[id] = Owner.Swallow;
                if (_buttons.Count == 0) Signal(Trigger.Shortcut, -1, Environment.TickCount64);
                return true;
            }
        }
        bool remote = _device == Device.Source && Route != Route.Local && Forward(key);
        _keys[id] = remote ? Owner.Peer : Owner.Local;
        return remote;
    }

    public bool Pointer(Packet input, Pixel point, bool injected, long now)
    {
        if (_closed) return false;
        if (injected)
        {
            if (input.Kind == Op.Move) _last = point;
            return false;
        }

        bool remote = _device == Device.Source && Route == Route.Both;
        if (input.Kind == Op.Move)
        {
            int dx = point.X - _last.X, dy = point.Y - _last.Y;
            // A suppressed cursor stays at the anchor. Every proposed position is
            // relative to that anchor, not to the previous proposed position.
            if (remote) return (dx == 0 && dy == 0) || Forward(new(Op.Move, dx, dy));
            _last = point;
            if (_buttons.Count == 0 && _rules.OnMove && _gesture.Moved(dx, dy, _rules.Distance, now))
                Signal(Trigger.Move, -1, now);
            if (_device == Device.Source && Route == Route.Local)
                Observe(point, _rules.Exit, now);
            return false;
        }
        if (input.Kind == Op.Button)
        {
            _gesture.Reset();
            if (input.B == 1)
            {
                if (!_buttons.Remove(input.A, out var owner)) return false;
                if (owner == Owner.Peer) Forward(input);
                return owner != Owner.Local;
            }
            if (!remote && _buttons.Count == 0) Signal(Trigger.Click, -1, now);
            bool sent = remote && Forward(input);
            _buttons[input.A] = sent ? Owner.Peer : Owner.Local;
            return sent;
        }
        if (input.Kind == Op.Wheel)
        {
            if (remote) return Forward(input);
            if (_buttons.Count == 0) Signal(Trigger.Wheel, -1, now);
        }
        return false;
    }

    private void Observe(Pixel position, Edge edge, long now)
    {
        bool eligible = edge != Edge.Off && now >= _edgeCooldown && _keys.Count == 0
            && _buttons.Count == 0 && _injectedButtons.Count == 0 && _injectedKeys.Count == 0;
        _gesture.ObserveEdge(eligible && _desktop.Bounds.At(position, edge), now);
    }

    public void Tick(long now)
    {
        if (_closed || !_gesture.Dwelled(_rules.Dwell, now)) return;
        var edge = _device == Device.Source ? _rules.Exit : Desktop.Opposite(_rules.Exit);
        var point = _desktop.Cursor;
        if (_desktop.Bounds.At(point, edge) && _buttons.Count == 0 && _keys.Count == 0
            && _injectedButtons.Count == 0 && _injectedKeys.Count == 0)
            Signal(Trigger.Boundary, _desktop.Bounds.Offset(point, edge), now);
    }

    private void Signal(Trigger trigger, int offset, long now)
    {
        var next = _rules.Decide(Route, _device, trigger);
        if (Route == next) return;
        if (_device == Device.Source) Commit(next, offset, now);
        else if (now >= _nextRequest || trigger != Trigger.Move)
        {
            _nextRequest = now + 50;
            Forward(new(Op.Request, (int)trigger, Generation, offset));
        }
    }

    private void Commit(Route next, int offset, long now)
    {
        if (next == Route || _buttons.Count > 0) return;
        if (Forward(new(Op.Focus, (int)next, Generation + 1, offset)))
            Apply(next, offset, now);
    }

    private void Apply(Route next, int offset, long now)
    {
        Generation++;
        _gesture.Reset();
        _edgeCooldown = now + 400;
        _nextRequest = 0;
        if (_device == Device.Source)
        {
            if (next == Route.Local)
            {
                foreach (int id in _keys.Keys.Where(id => _keys[id] == Owner.Peer).ToArray())
                    _keys[id] = Owner.Swallow;
            }
            if (next == Route.Both)
            {
                _restore = _desktop.Cursor;
                _last = _desktop.Center;
                if (!_desktop.Warp(_last)) _lost();
            }
            else if (Route == Route.Both)
            {
                _last = offset >= 0 ? _desktop.Bounds.Entry(_rules.Exit, offset) : _restore;
                if (!_desktop.Warp(_last)) _lost();
            }
        }
        else
        {
            if (next == Route.Local) ReleaseAll();
            if (next == Route.Both && offset >= 0)
            {
                _last = _desktop.Bounds.Entry(Desktop.Opposite(_rules.Exit), offset);
                if (!_desktop.Warp(_last)) _lost();
            }
        }
        Route = next;
        _changed(next);
    }

    public void Receive(Packet packet, long now)
    {
        if (_closed) return;
        if (_device == Device.Source)
        {
            if (packet.Kind != Op.Request) throw new InvalidDataException("键盘端只接受切换请求");
            if (packet.B != Generation) return;
            var trigger = (Trigger)packet.A;
            var next = _rules.Decide(Route, Device.Receiver, trigger);
            Commit(next, trigger == Trigger.Boundary ? packet.C : -1, now);
            return;
        }
        if (packet.Kind == Op.Focus)
        {
            if (packet.B != Generation + 1) throw new InvalidDataException("切换顺序错误");
            Apply((Route)packet.A, packet.C, now);
            return;
        }
        if (packet.D != Generation || Route == Route.Local) return;
        switch (packet.Kind)
        {
            case Op.Key:
                packet = KeyMapping.Normalize(packet);
                if ((packet.C & 2) == 0) _injectedKeys[KeyId(packet)] = packet;
                else if (!_injectedKeys.ContainsKey(KeyId(packet))) return;
                break;
            case Op.Button when Route == Route.Both:
                if (packet.B == 0) _injectedButtons.Add(packet.A);
                else if (!_injectedButtons.Contains(packet.A)) return;
                break;
            case Op.Move when Route == Route.Both:
                var p = _desktop.Cursor;
                var target = _desktop.Bounds.Clamp(new(p.X + packet.A, p.Y + packet.B));
                if (!_desktop.Warp(target)) _lost();
                Observe(target, Desktop.Opposite(_rules.Exit), now);
                return;
            case Op.Wheel when Route == Route.Both:
                break;
            default: throw new InvalidDataException("无效的输入类型");
        }
        if (!_desktop.Inject(packet)) { _lost(); return; }
        if (packet.Kind == Op.Button && packet.B == 1) _injectedButtons.Remove(packet.A);
        if (packet.Kind == Op.Key && (packet.C & 2) != 0) _injectedKeys.Remove(KeyId(packet));
        _gesture.Reset();
    }

    private void ReleaseAll()
    {
        foreach (var key in _injectedKeys.Values.Reverse()) _desktop.Inject(key with { C = key.C | 2 });
        foreach (var button in _injectedButtons) _desktop.Inject(new(Op.Button, button, 1));
        _injectedKeys.Clear();
        _injectedButtons.Clear();
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        if (_device == Device.Source && Route == Route.Both) _desktop.Warp(_restore);
        ReleaseAll();
        _keys.Clear();
        _buttons.Clear();
        Route = Route.Local;
    }
}
