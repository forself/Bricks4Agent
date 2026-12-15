#Requires -Version 5.1
param(
    [Parameter(Mandatory)][string]$ConfigPath,
    [int]$BrokerPort = 5361,
    [switch]$CheckLive
)
$ErrorActionPreference = 'Stop'
$section = $null
if (Test-Path -LiteralPath $ConfigPath -PathType Leaf) {
    try {
        $options = @{}
        if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $options.DateKind = 'String' }
        $config = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json @options
        if ($config -isnot [pscustomobject]) { throw 'Invalid root.' }
        $section = $config.PSObject.Properties['RemoteAdmin']
    } catch { throw 'Cannot read production settings for the remote admin preflight.' }
}
if ($null -eq $section) {
    # Older launches supplied the grant only to the Broker process. A running
    # listener is not an authorization source: do not reconstruct one from it.
    if ($CheckLive) {
        $listeners = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
        if ($listeners | Where-Object { $_.Port -eq 54187 -and $_.Address.Equals([Net.IPAddress]::Loopback) }) {
            throw 'The demo listener is running but its grant is not in production settings. Restart stopped before changing any service.'
        }
    }
    return
}
try {
    $s = $section.Value
    if ($s -isnot [pscustomobject] -or $null -eq $s.PSObject.Properties['Port']) { throw 'Invalid section.' }
    $port = 0
    if (![int]::TryParse([string]$s.Port, [ref]$port)) { throw 'Invalid port.' }
    if ($port -eq 0) { return @{Port=0} }
    if ($port -lt 1024 -or $port -gt 65535 -or $port -eq $BrokerPort) { throw 'Invalid port.' }
    $names = @('Port','Origin','Emails','ExpiresAt','KeySha256')
    if (Compare-Object $names @($s.PSObject.Properties.Name)) { throw 'Unexpected fields.' }
    $origin = [uri]$s.Origin
    if (!$origin.IsAbsoluteUri -or $origin.Scheme -ne 'https' -or !$origin.IsDefaultPort -or
        $origin.UserInfo -or $origin.PathAndQuery -ne '/' -or $origin.Fragment) { throw 'Invalid origin.' }
    if ($s.KeySha256 -isnot [string] -or $s.KeySha256 -notmatch '\A[0-9a-f]{64}\z') { throw 'Invalid key digest.' }
    if ($s.Emails -isnot [string] -or ($s.Emails.Split(',') | Where-Object {
        $_.Trim() -notmatch '\A[^@,\s*]+@[^@,\s*]+\.[^@,\s*]+\z'
    } | Measure-Object).Count -gt 0) { throw 'Invalid presenters.' }
    $raw = $s.ExpiresAt
    if ($raw -is [datetime]) { $raw = $raw.ToString('o') }
    if ($raw -isnot [string] -or $raw -notmatch '(?:Z|[+-]\d\d:\d\d)\z') { throw 'Invalid expiry.' }
    $until = [DateTimeOffset]::Parse($raw, [Globalization.CultureInfo]::InvariantCulture)
    $now = [DateTimeOffset]::UtcNow
    if ($until -le $now) { return @{Port=0} }
    if ($until -gt $now.AddHours(8)) { throw 'Invalid grant duration.' }
    return @{Port=$port;Origin=$s.Origin;Emails=$s.Emails;KeySha256=$s.KeySha256;ExpiresAt=$until.ToUniversalTime().ToString('o')}
} catch {
    throw 'Cannot preserve the existing RemoteAdmin grant. Check the production settings before restarting.'
}
