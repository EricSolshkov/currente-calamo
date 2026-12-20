using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace CurrenteCalamo;

// Values used by INetFwPolicy2 and INetFwRule.Profiles.
internal enum FirewallProfile { Domain = 1, Private = 2, Public = 4 }
internal enum FirewallState { Ready, Missing, Blocked, Managed, Unknown }

internal sealed record ReceiverNetwork(IPAddress Local, int Prefix, int Index, string Adapter,
    string AdapterType, FirewallProfile Profile)
{
    public string ProfileName => Profile switch
    {
        FirewallProfile.Public => "公用网络",
        FirewallProfile.Private => "专用网络",
        _ => "域网络"
    };

    // Never turn an unusually wide adapter mask into an exception for Internet addresses.
    public IPNetwork Subnet
    {
        get
        {
            int minimum = Local.GetAddressBytes()[0] switch { 10 => 8, 172 => 12, _ => 16 };
            int bits = Math.Max(minimum, Prefix);
            var bytes = Local.GetAddressBytes();
            var address = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            BinaryPrimitives.WriteUInt32BigEndian(bytes, address & (uint.MaxValue << (32 - bits)));
            return new IPNetwork(new IPAddress(bytes), bits);
        }
    }
}

internal sealed record FirewallCheck(FirewallState State, ReceiverNetwork? Network = null, IPAddress? Peer = null)
{
    public bool CanRepair => Network != null && State is FirewallState.Missing or FirewallState.Blocked;
    public string Scope => Peer?.ToString() ?? Network?.Subnet.ToString() ?? "";
}

// Only enabled, inbound TCP (or any-protocol) rules are supplied by the Windows reader.
internal sealed record InboundRule(string Program, bool Block, int Profiles, string Ports,
    string Local, string Remote, string[] Interfaces, string InterfaceTypes);

internal static class FirewallPolicy
{
    private static bool Any(string value) => value is "" or "*" or "Any";

    private static bool PortMatches(string ports) => Any(ports) || ports.Split(',').Any(part =>
    {
        var ends = part.Split('-', 2);
        return int.TryParse(ends[0], out int first) && int.TryParse(ends[^1], out int last)
            && first <= Lan.Port && Lan.Port <= last;
    });

    private static bool V4(string text, out IPAddress address) =>
        IPAddress.TryParse(text, out address!) && address.AddressFamily == AddressFamily.InterNetwork;

    private static uint Number(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    // COM can return a single host as a range, or a network with a dotted mask.
    internal static bool Includes(string list, IPAddress address, IPNetwork subnet)
    {
        foreach (string part in list.Split(',', StringSplitOptions.TrimEntries))
        {
            if (Any(part)) return true;
            if (part.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase) && subnet.Contains(address)) return true;
            var range = part.Split('-', 2);
            if (range.Length == 2 && V4(range[0], out var start) && V4(range[1], out var end)
                && Number(start) <= Number(address) && Number(address) <= Number(end)) return true;
            var pair = part.Split('/', 2);
            if (!V4(pair[0], out var ip)) continue;
            if (pair.Length == 1)
            {
                if (ip.Equals(address)) return true;
                continue;
            }
            uint mask;
            if (int.TryParse(pair[1], out int bits) && bits is >= 0 and <= 32)
                mask = bits == 0 ? 0 : uint.MaxValue << (32 - bits);
            else if (V4(pair[1], out var netmask)) mask = Number(netmask);
            else continue;
            if ((Number(address) & mask) == (Number(ip) & mask)) return true;
        }
        return false;
    }

    private static IPAddress? SingleHost(string range)
    {
        var pair = range.Split(['-', '/'], 2);
        if (!V4(pair[0], out var ip)) return null;
        return pair.Length == 1 || pair[1] == pair[0] || pair[1] is "32" or "255.255.255.255" ? ip : null;
    }

    internal static bool IsProduct(string program) =>
        Path.GetFileName(program).Equals(App.ProductId + ".exe", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(program).Equals("CrossDeviceCursor.exe", StringComparison.OrdinalIgnoreCase);

    internal static FirewallCheck Evaluate(ReceiverNetwork network, string executable, IEnumerable<InboundRule> rules,
        bool defaultAllow, bool canModify)
    {
        var subnet = network.Subnet;
        bool Relevant(InboundRule rule) =>
            (rule.Profiles & (int)network.Profile) != 0 && PortMatches(rule.Ports)
            && Includes(rule.Local, network.Local, subnet)
            && (rule.Interfaces.Length == 0 || rule.Interfaces.Contains(network.Adapter, StringComparer.OrdinalIgnoreCase))
            && (rule.InterfaceTypes == "All" || rule.InterfaceTypes.Split(',', StringSplitOptions.TrimEntries)
                .Contains(network.AdapterType, StringComparer.OrdinalIgnoreCase));

        var relevant = rules.Where(Relevant).ToArray();
        var current = relevant.Where(r => Any(r.Program)
            || r.Program.Equals(executable, StringComparison.OrdinalIgnoreCase)).ToArray();

        // The receiver doesn't know the connecting IP before listening. Preserve a previous
        // single-host exception for this adapter, including after an executable move.
        var peers = relevant.Where(r => !r.Block && IsProduct(r.Program) && r.Ports == Lan.Port.ToString())
            .Select(r => SingleHost(r.Remote))
            .OfType<IPAddress>().Where(ip => !ip.Equals(network.Local) && subnet.Contains(ip))
            .Distinct().ToArray();
        var peer = peers.Length == 1 ? peers[0] : null;
        bool MatchesPeer(InboundRule r) => peer != null ? Includes(r.Remote, peer, subnet)
            : Includes(r.Remote, network.Local, subnet)
              || SingleHost(r.Remote) is { } host && subnet.Contains(host);

        var blocks = current.Where(r => r.Block && MatchesPeer(r)).ToArray();
        if (blocks.Length == 0 && (defaultAllow || current.Any(r => !r.Block && MatchesPeer(r))))
            return new(FirewallState.Ready, network, peer);
        if (!canModify || blocks.Any(r => Any(r.Program)) || peers.Length > 1 || network.Prefix == 32)
            return new(FirewallState.Managed, network);
        return new(blocks.Length == 0 ? FirewallState.Missing : FirewallState.Blocked, network, peer);
    }
}
