using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CurrenteCalamo;

internal static partial class Program
{
    private static void TestFirewallPrompt(MainWindow window, Action<string> capture)
    {
        var frame = new DispatcherFrame();
        var run = window.Dispatcher.InvokeAsync(async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var net = new ReceiverNetwork(IPAddress.Parse("192.168.1.27"), 24, 7, "WLAN", "Wireless", FirewallProfile.Public);
            var result = new FirewallCheck(FirewallState.Blocked, net, IPAddress.Parse("192.168.1.42"));
            int attempts = 0, reads = 0;
            Task<FirewallCheck> Inspect() { reads++; return Task.FromResult(result); }
            Task<string?> Repair(FirewallCheck check)
            {
                attempts++;
                if (attempts == 1) return Task.FromResult<string?>("已取消管理员授权，未更改防火墙规则。");
                result = new(FirewallState.Ready, net);
                return Task.FromResult<string?>(null);
            }
            Task Start() => window.PrepareReceiverAsync(@"D:\Tools\currente-calamo\currente-calamo.exe", Inspect, Repair, stop.Token);
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                var pending = Start();
                Check(!pending.IsCompleted && attempts == 0 && window.FirewallScope.Text.Contains("192.168.1.42")
                    && !window.Start.IsDefault && window.FirewallAction.Content.Equals("一键放行"),
                    "receiver prompts with a previous peer before requesting elevation");
                capture("firewall");
                Click(window.FirewallAction);
                await Dispatcher.Yield(DispatcherPriority.Background);
                Check(!pending.IsCompleted && attempts == 1 && window.FirewallError.Visibility == Visibility.Visible,
                    "cancelling UAC leaves the prompt available for retry");
                capture("firewall-retry");
                Click(window.FirewallAction);
                await pending;
                Check(attempts == 2 && reads == 3 && window.FirewallPanel.Visibility == Visibility.Collapsed,
                    "repair rechecks policy before starting the listener");
                await Start();
                Check(attempts == 2, "an effective rule proceeds without a prompt");
                result = new(FirewallState.Missing, net);
                pending = Start();
                Check(window.FirewallScope.Text.Contains("192.168.1.0/24"), "first-run notice shows the proposed subnet");
                Click(window.FirewallSkip);
                await pending;
                Check(attempts == 2, "skipping the prompt makes no firewall changes");
                result = new(FirewallState.Managed, net);
                pending = Start();
                Check(window.FirewallAction.Content.Equals("重新检查"), "managed policies offer recheck only");
                stop.Cancel();
                try { await pending; } catch (OperationCanceledException) { }
                Check(pending.IsCanceled && window.FirewallPanel.Visibility == Visibility.Collapsed && attempts == 2,
                    "stopping during the prompt cancels startup");
            }
            finally { frame.Continue = false; }
        }).Task.Unwrap();
        Dispatcher.PushFrame(frame);
        run.GetAwaiter().GetResult();
    }

    // Optional, read-only smoke test on Windows. No UAC, rule edits or listener.
    private static void InspectFirewall(IPAddress local)
    {
        var network = ReceiverFirewall.NetworkFor(local);
        Console.WriteLine($"{network.Adapter} {network.Profile} {network.Subnet}");
        foreach (var location in new[] { "artifacts/publish/win-x64", "artifacts/relocated" })
        {
            var exe = Path.GetFullPath(Path.Combine(location, "currente-calamo.exe"));
            var check = ReceiverFirewall.Inspect(network, exe);
            Console.WriteLine($"{location} {check.State} {check.Scope}");
        }
    }

    private static void TestFirewall()
    {
        const string image = @"D:\Tools\currente-calamo.exe";
        var net = new ReceiverNetwork(IPAddress.Parse("192.168.1.27"), 24, 9, "Wi-Fi", "Wireless", FirewallProfile.Public);
        var rule = new InboundRule(image, false, 4, "45832", "192.168.1.27-192.168.1.27",
            "192.168.1.42-192.168.1.42", ["Wi-Fi"], "All");
        var old = rule with { Program = @"C:\Old\currente-calamo.exe" };
        var block = rule with { Block = true, Local = "*", Remote = "*", Ports = "*", Interfaces = [] };
        FirewallCheck CheckRules(params InboundRule[] rules) => FirewallPolicy.Evaluate(net, image, rules, false, true);
        Check(CheckRules(rule).State == FirewallState.Ready, "an exact per-adapter receiver allowance needs no elevation");
        Check(CheckRules().Scope == "192.168.1.0/24" && CheckRules().State == FirewallState.Missing,
            "first setup proposes only the selected private subnet");
        Check(CheckRules(old) is { State: FirewallState.Missing, Scope: "192.168.1.42" }
            && CheckRules(old with { Program = @"D:\Old\CrossDeviceCursor.exe" }).Scope == "192.168.1.42",
            "moved and legacy executables preserve a previous one-host scope");
        Check(CheckRules(rule, block) is { State: FirewallState.Blocked, Scope: "192.168.1.42" }
            && CheckRules(block, rule).State == FirewallState.Blocked, "explicit TCP block wins regardless of order");
        Check(CheckRules(rule with { Profiles = 2 }, rule with { Interfaces = ["VPN"] },
            rule with { Ports = "45833" }, rule with { Local = "192.168.2.27" },
            rule with { Remote = "192.168.2.42" }, rule with { InterfaceTypes = "Lan" }).State == FirewallState.Missing,
            "profile, interface, address and port of other rules cannot suppress the prompt");
        Check(CheckRules(rule with { Ports = "80,45830-45839", Local = "192.168.1.0/255.255.255.0",
            Remote = "LocalSubnet", Profiles = 6 }).State == FirewallState.Ready,
            "port ranges, dotted masks, multi-profile rules and LocalSubnet");
        Check(!CheckRules(block with { Program = "" }).CanRepair
            && !FirewallPolicy.Evaluate(net, image, [], false, false).CanRepair,
            "machine-wide blocks and policy restrictions cannot be changed");
        Check(FirewallPolicy.Evaluate(net, image, [], true, true).State == FirewallState.Ready
            && (net with { Prefix = 0 }).Subnet.ToString() == "192.168.0.0/16",
            "default allow is respected and an invalidly broad mask cannot expose a public range");
        var command = ReceiverFirewall.RepairCommand(CheckRules(old, block));
        Check(command.UseShellExecute && command.Verb == "runas" && Path.IsPathFullyQualified(command.FileName)
            && !command.ArgumentList[^1].Contains(image) && command.ArgumentList[^1].Contains("'192.168.1.42' 45832"),
            "only a typed receiver scope reaches the embedded elevation command");
    }
}
