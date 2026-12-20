using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace CurrenteCalamo;

internal static class ReceiverFirewall
{
    private static dynamic Com(string name) => Activator.CreateInstance(Type.GetTypeFromProgID(name, true)!)!;

    // CurrentProfileTypes is a bitmask for *all* active adapters. Choose the profile
    // attached to the address the receiver actually binds, even with a VPN present.
    internal static ReceiverNetwork NetworkFor(IPAddress local)
    {
        if (!Lan.Private(local)) throw new ArgumentException("需要局域网 IPv4 地址。");
        var binding = (from card in NetworkInterface.GetAllNetworkInterfaces()
                       where card.OperationalStatus == OperationalStatus.Up
                       let properties = card.GetIPProperties()
                       from ip in properties.UnicastAddresses
                       where ip.Address.Equals(local)
                       select (card, ip.PrefixLength, properties.GetIPv4Properties().Index)).Single();
        dynamic locator = Com("WbemScripting.SWbemLocator");
        dynamic provider = locator.ConnectServer(".", @"root\StandardCimv2");
        string query = $"SELECT NetworkCategory FROM MSFT_NetConnectionProfile WHERE InterfaceIndex={binding.Index}";
        var categories = new List<int>();
        foreach (dynamic entry in provider.ExecQuery(query))
            categories.Add((int)entry.Properties_.Item("NetworkCategory").Value);
        var profile = categories.Distinct().Single() switch
        {
            0 => FirewallProfile.Public,
            1 => FirewallProfile.Private,
            2 => FirewallProfile.Domain,
            _ => throw new InvalidOperationException("无法确定网络类型。")
        };
        string type = binding.card.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => "Wireless",
            NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel => "RemoteAccess",
            _ => "Lan"
        };
        return new(local, binding.PrefixLength, binding.Index, binding.card.Name, type, profile);
    }

    private static string[] Names(object? list) => list is Array values ? values.OfType<string>().ToArray() : [];

    private static IEnumerable<InboundRule> ReadRules(object collection)
    {
        foreach (dynamic rule in (System.Collections.IEnumerable)collection)
        {
            if (!(bool)rule.Enabled || (int)rule.Direction != 1 || (int)rule.Protocol is not (6 or 256)) continue;
            string program = rule.ApplicationName ?? "";
            if (program is not ("" or "*") && !FirewallPolicy.IsProduct(program)) continue;
            if (!string.IsNullOrEmpty((string?)rule.ServiceName)
                || !string.IsNullOrEmpty((string?)rule.LocalAppPackageId)
                || !string.IsNullOrEmpty((string?)rule.LocalUserAuthorizedList)) continue;
            if ((int)rule.Protocol == 6 && (string?)rule.RemotePorts is not (null or "" or "*")) continue;
            yield return new(program, (int)rule.Action == 0, (int)rule.Profiles,
                (int)rule.Protocol == 6 ? (string?)rule.LocalPorts ?? "*" : "*",
                rule.LocalAddresses ?? "*", rule.RemoteAddresses ?? "*",
                Names(rule.Interfaces), rule.InterfaceTypes ?? "All");
        }
    }

    internal static FirewallCheck Inspect(ReceiverNetwork network, string executable)
    {
        dynamic policy = Com("HNetCfg.FwPolicy2");
        int profile = (int)network.Profile;
        if (!(bool)policy.FirewallEnabled[profile]
            || Names((object?)policy.ExcludedInterfaces[profile]).Contains(network.Adapter, StringComparer.OrdinalIgnoreCase))
            return new(FirewallState.Ready, network);
        if ((bool)policy.BlockAllInboundTraffic[profile]) return new(FirewallState.Managed, network);
        return FirewallPolicy.Evaluate(network, executable, ReadRules((object)policy.Rules),
            (int)policy.DefaultInboundAction[profile] == 1, (int)policy.LocalPolicyModifyState == 0);
    }

    internal static FirewallCheck Check(IPAddress local)
    {
        string? exe = Environment.ProcessPath;
        if (exe == null || !Path.GetFileName(exe).Equals(App.ProductId + ".exe", StringComparison.OrdinalIgnoreCase))
            return new(FirewallState.Unknown);
        return Inspect(NetworkFor(local), exe);
    }

    // The privileged operation is a fixed embedded script. No commands, file paths, network
    // names or user input are supplied to PowerShell. It resolves the image from the live PID.
    internal static ProcessStartInfo RepairCommand(FirewallCheck check)
    {
        if (!check.CanRepair || check.Network is not { } network || !Lan.Private(network.Local)
            || network.Prefix is < 0 or > 31 || !Enum.IsDefined(network.Profile)
            || check.Peer is { } peer && (!network.Subnet.Contains(peer) || peer.Equals(network.Local)))
            throw new ArgumentException("放行范围无效。");

        using var stream = typeof(ReceiverFirewall).Assembly.GetManifestResourceStream("AllowReceiver.ps1")!;
        using var reader = new StreamReader(stream);
        using var self = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            WorkingDirectory = Environment.SystemDirectory, UseShellExecute = true, Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(FormattableString.Invariant(
            $"& {{\n{reader.ReadToEnd()}\n}} {self.Id} {self.StartTime.ToFileTimeUtc()} {network.Index} '{network.Local}' {network.Prefix} '{network.Profile}' '{check.Scope}' {Lan.Port}"));
        return start;
    }

    internal static async Task<string?> RepairAsync(FirewallCheck check, CancellationToken token)
    {
        try
        {
            var start = RepairCommand(check);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            await process.WaitForExitAsync(token);
            return process.ExitCode switch
            {
                0 => null,
                2 => "程序或网络已变化，请停止后重新开启接收。",
                3 => "有自定义阻止规则或管理策略，请联系管理员。",
                _ => "未能写入规则，请检查 Windows 防火墙服务和管理员权限。"
            };
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "已取消管理员授权，未更改防火墙规则。";
        }
    }
}
