[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$LaptopAddress,
    [Parameter(Mandatory)][string]$PhoneAddress,
    [ValidateRange(1024,65535)][int]$Port = 18766
)

$ErrorActionPreference = 'Stop'

function Confirm-TailnetIPv4([string]$Value) {
    $address = [Net.IPAddress]::Parse($Value)
    if ($address.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork) {
        throw 'Use an IPv4 Tailscale address.'
    }
    $bytes = $address.GetAddressBytes()
    if ($bytes[0] -ne 100 -or $bytes[1] -lt 64 -or $bytes[1] -gt 127) {
        throw 'The address is outside the Tailscale IPv4 range.'
    }
    return $address.ToString()
}

$laptop = Confirm-TailnetIPv4 $LaptopAddress
$phone = Confirm-TailnetIPv4 $PhoneAddress
$adapter = Get-NetIPAddress -AddressFamily IPv4 -IPAddress $laptop |
    Where-Object InterfaceAlias -Like '*Tailscale*' |
    Select-Object -First 1
if (-not $adapter) { throw 'The laptop address does not belong to its Tailscale interface.' }
if ($laptop -eq $phone) { throw 'Enter the separate Tailscale address of the phone.' }

$rule = "Nivora-Tailnet-$Port-$phone"
if (-not $PSCmdlet.ShouldProcess("$phone through $($adapter.InterfaceAlias) to local TCP $Port", 'Allow Nivora')) { return }
$options = @{
    Name = $rule
    Enabled = 'True'
    Direction = 'Inbound'
    Action = 'Allow'
    Profile = 'Any'
    Protocol = 'TCP'
    LocalPort = $Port
    LocalAddress = $laptop
    RemoteAddress = $phone
    InterfaceAlias = $adapter.InterfaceAlias
}
if (Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue) {
    Set-NetFirewallRule @options
} else {
    New-NetFirewallRule @options -DisplayName "Nivora on Tailscale (TCP $Port)" | Out-Null
}
