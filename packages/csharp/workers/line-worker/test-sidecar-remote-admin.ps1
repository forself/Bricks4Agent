#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$reader = Join-Path $PSScriptRoot 'read-sidecar-remote-admin.ps1'
$file = Join-Path ([IO.Path]::GetTempPath()) ('b4a-demo-test-' + [guid]::NewGuid().ToString('N') + '.json')
function Read-TestGrant($grant) {
    [IO.File]::WriteAllText($file, (@{RemoteAdmin=$grant;Other='unrelated'} | ConvertTo-Json -Depth 4))
    & $reader -ConfigPath $file
}
try {
    if ($null -ne (& $reader -ConfigPath $file)) { throw 'Fresh install enabled.' }
    [IO.File]::WriteAllText($file,'{}')
    if ($null -ne (& $reader -ConfigPath $file)) { throw 'Missing grant enabled.' }
    $until = [DateTimeOffset]::UtcNow.AddHours(2).ToOffset([TimeSpan]::FromHours(8))
    $grant = @{Port=54187;Origin='https://demo.example.org';Emails='a@example.org,b@example.org';KeySha256=('12' * 32);ExpiresAt=$until.ToString('o')}
    $got = Read-TestGrant $grant
    if ($got.Count -ne 5 -or ([DateTimeOffset]::Parse($got.ExpiresAt)) -ne $until) { throw 'Grant was extended or truncated.' }
    foreach ($k in 'Port','Origin','Emails','KeySha256') {
        if ($got[$k] -cne $grant[$k]) { throw 'Grant was changed.' }
    }
    if ((Read-TestGrant @{Port=0}).Port -ne 0) { throw 'Disabled grant enabled.' }
    $expired = $grant.Clone()
    $expired.ExpiresAt = [DateTimeOffset]::UtcNow.AddMinutes(-1).ToString('o')
    if ((Read-TestGrant $expired).Port -ne 0) { throw 'Expired grant revived.' }
    foreach ($bad in @(@{Origin='http://demo.example.org'},@{Emails='*@example.org'},@{Port=5361},
                       @{KeySha256='invalid'},@{ExpiresAt='2026-12-11T10:10:10'},@{ExtraScope='unknown'},
                       @{ExpiresAt=[DateTimeOffset]::UtcNow.AddHours(9).ToString('o')})) {
        $inputGrant=$grant.Clone()
        foreach ($k in $bad.Keys) { $inputGrant[$k]=$bad[$k] }
        $failed=$false
        try { $null=Read-TestGrant $inputGrant } catch { $failed=$true }
        if (!$failed) { throw ('Accepted malformed grant: '+($bad.Keys -join ',')) }
    }
    'PASS: absent, disabled, active, timezone, expired, malformed and overlong grants.'
} finally {
    if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) }
}
