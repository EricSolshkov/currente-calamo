using System.Net;
using System.Windows;

namespace CurrenteCalamo;

public partial class MainWindow
{
    private bool _checkingFirewall;
    private TaskCompletionSource<bool>? _firewallDecision;

    private void ConfirmFirewall(object sender, RoutedEventArgs e) => _firewallDecision?.TrySetResult(true);
    private void SkipFirewall(object sender, RoutedEventArgs e) => _firewallDecision?.TrySetResult(false);

    private void ShowFirewallPrompt(FirewallCheck check, string? error, string image)
    {
        FirewallTitle.Text = check.State switch
        {
            FirewallState.Blocked => "Windows 防火墙正在阻止接收",
            FirewallState.Missing => "当前程序缺少入站放行规则",
            FirewallState.Managed => "需要手动检查防火墙策略",
            _ => "无法确认防火墙状态"
        };
        FirewallNote.Text = check.CanRepair
            ? "请确认这是可信网络。点击「一键放行」并同意 Windows 管理员授权后，程序会重新检查并自动开启接收。"
            : check.State == FirewallState.Managed
                ? "当前策略或地址范围不适合自动修改。请手动核对入站规则，或联系管理员。"
                : "请确认网卡已连接、Windows 防火墙服务正常。可重新检查或跳过此步骤。";
        FirewallEndpoint.Text = check.Network is { } net
            ? $"{net.Adapter} · {net.ProfileName}    {net.Local}  ·  TCP {Lan.Port}"
            : $"本机 {ListenAddress.SelectedItem}  ·  TCP {Lan.Port}";
        FirewallScope.Text = !check.CanRepair ? "程序不会修改现有规则。"
            : check.Peer != null ? $"仅允许原规则中的键盘端 {check.Peer} 连接"
            : $"仅允许当前子网 {check.Scope} 内的设备连接";
        FirewallImage.Text = "程序路径  " + image;
        FirewallError.Text = error ?? "";
        FirewallError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        FirewallAction.Content = check.CanRepair ? "一键放行" : "重新检查";
        FirewallAction.IsEnabled = FirewallSkip.IsEnabled = true;
        FirewallPanel.Visibility = Visibility.Visible;
        RefreshView();
        Say("跳过后仍会尝试接收，但键盘端可能无法连接。");
    }

    private Task PrepareReceiverAsync(IPAddress address, CancellationToken cycle) => PrepareReceiverAsync(
        Environment.ProcessPath ?? App.ProductId,
        () => Task.Run(() => ReceiverFirewall.Check(address), cycle),
        check => Task.Run(() => ReceiverFirewall.RepairAsync(check, cycle), cycle), cycle);

    internal async Task PrepareReceiverAsync(string image, Func<Task<FirewallCheck>> inspect,
        Func<FirewallCheck, Task<string?>> repair, CancellationToken cycle)
    {
        _checkingFirewall = true;
        RefreshView();
        string? error = null;
        try
        {
            while (true)
            {
                Say("正在检查 Windows 防火墙…");
                FirewallCheck check;
                try
                {
                    check = await inspect().WaitAsync(TimeSpan.FromSeconds(8), cycle);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    check = new(FirewallState.Unknown);
                }
                cycle.ThrowIfCancellationRequested();
                if (check.State == FirewallState.Ready) return;

                _firewallDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ShowFirewallPrompt(check, error, image);
                if (!await _firewallDecision.Task.WaitAsync(cycle)) return;
                FirewallAction.IsEnabled = FirewallSkip.IsEnabled = false;
                error = null;
                if (!check.CanRepair) continue;

                Say("请在 Windows 授权提示中确认本次放行。");
                try
                {
                    error = await repair(check)
                        ?? "复查时仍未找到可用规则，请检查防火墙策略。";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = "无法启动防火墙修复，请检查管理员权限或手动设置规则。";
                }
            }
        }
        finally
        {
            _checkingFirewall = false;
            _firewallDecision = null;
            FirewallPanel.Visibility = Visibility.Collapsed;
            RefreshView();
        }
    }
}
