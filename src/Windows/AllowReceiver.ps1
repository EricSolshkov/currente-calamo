# Embedded in the executable. The arguments are numeric IDs, IPv4 values and a profile enum.
param(
    [int] $ReceiverId, [long] $StartTime, [int] $Index, [string] $LocalIP,
    [int] $Prefix, [ValidateSet('Public','Private','Domain')] [string] $Profile,
    [string] $RemoteIP, [int] $Port
)

$ErrorActionPreference = 'Stop'
$env:PSModulePath = Join-Path $PSHOME 'Modules'
try {
    $receiver = Get-Process -Id $ReceiverId
    $image = $receiver.Path
    if ($receiver.StartTime.ToFileTimeUtc() -ne $StartTime -or
        [IO.Path]::GetFileName($image) -ne 'currente-calamo.exe' -or $Port -ne 45832) { exit 2 }

    $ip = @(Get-NetIPAddress -InterfaceIndex $Index -AddressFamily IPv4 -IPAddress $LocalIP)
    $connection = @(Get-NetConnectionProfile -InterfaceIndex $Index)
    if ($ip.Count -ne 1 -or $ip[0].PrefixLength -ne $Prefix -or $connection.Count -ne 1) { exit 2 }
    $category = [string]$connection[0].NetworkCategory
    if ($category -eq 'DomainAuthenticated') { $category = 'Domain' }
    if ($category -ne $Profile) { exit 2 }
    $policy = Get-NetFirewallProfile -PolicyStore ActiveStore -Name $Profile
    if ([string]$policy.AllowLocalFirewallRules -eq 'False' -or [string]$policy.AllowInboundRules -eq 'False') { exit 3 }

    $params = @{
        Program = $image
        InterfaceAlias = [Management.Automation.WildcardPattern]::Escape($ip[0].InterfaceAlias)
        Profile = $Profile
        Direction = 'Inbound'
        Action = 'Allow'
        Enabled = 'True'
        Protocol = 'TCP'
        LocalPort = $Port
        LocalAddress = $LocalIP
        RemoteAddress = $RemoteIP
        EdgeTraversalPolicy = 'Block'
    }

    # Only a Windows-generated, local, per-image TCP prompt rule may be converted.
    # Never remove a block by display name (the UDP rule has the same name).
    $automatic = @()
    $ruleName = 'currente-calamo TCP ' + $Profile + ' ' + $Index + ' ' + $LocalIP + ' ' + $RemoteIP + ' ' + $image
    $rules = Get-NetFirewallApplicationFilter -PolicyStore PersistentStore |
        Where-Object { $_.Program -eq $image } | Get-NetFirewallRule
    foreach ($rule in $rules) {
        if ($rule.Name -eq $ruleName) { exit 3 }
        if ($rule.Direction -ne 'Inbound' -or $rule.Enabled -ne 'True' -or $rule.Action -ne 'Block') { continue }
        if ($rule.Profile -ne 'Any' -and $Profile -notin ([string]$rule.Profile -split ',\s*')) { continue }
        $ports = $rule | Get-NetFirewallPortFilter
        if ($ports.Protocol -notin @('TCP','Any')) { continue }
        if ($ports.Protocol -ne 'TCP' -or $rule.Profile -ne $Profile -or
            $rule.Name -notmatch '^TCP Query User\{[0-9a-f-]{36}\}(.+)$' -or $Matches[1] -ne $image -or
            ($ports.LocalPort -join ',') -ne 'Any' -or ($ports.RemotePort -join ',') -ne 'Any') { exit 3 }
        $addresses = $rule | Get-NetFirewallAddressFilter
        if (($addresses.LocalAddress -join ',') -ne 'Any' -or ($addresses.RemoteAddress -join ',') -ne 'Any') { exit 3 }
        $automatic += $rule
    }

    if ($receiver.HasExited) { exit 2 }
    if ($automatic.Count -gt 1) { exit 3 }
    if ($automatic.Count -eq 1) {
        Set-NetFirewallRule -InputObject $automatic[0] @params
    } else {
        New-NetFirewallRule -PolicyStore PersistentStore -Name $ruleName -DisplayName '游毫越案 / currente-calamo (TCP 45832)' @params | Out-Null
    }
    exit 0
} catch {
    exit 1
}
