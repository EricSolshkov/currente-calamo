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
