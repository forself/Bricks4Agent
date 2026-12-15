#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$reader = Join-Path $PSScriptRoot 'read-sidecar-line-media.ps1'
$file = Join-Path ([IO.Path]::GetTempPath()) ("line-media-" + [guid]::NewGuid().ToString("N") + ".json")
try {
    if ($null -ne (& $reader -ConfigPath $file)) { throw 'Fresh installs must not enable media.' }
    foreach ($enabled in $true, $false) {
        $expected = [ordered]@{Enabled=$enabled; Ffmpeg='fixture'; Nested=@{Example=7}}
        [IO.File]::WriteAllText($file, (@{LineMedia=$expected; Other='not copied'} | ConvertTo-Json -Depth 8))
        $settings = & $reader -ConfigPath $file
        if ($settings.Enabled -ne $enabled -or $settings.Ffmpeg -ne 'fixture' -or $settings.Nested.Example -ne 7 -or $settings.Other) { throw 'Media settings changed.' }
    }
    [IO.File]::WriteAllText($file,'{}')
    if ($null -ne (& $reader -ConfigPath $file)) { throw 'Missing section must remain missing.' }
    foreach ($invalid in 'not-json','{"LineMedia":false}') {
        [IO.File]::WriteAllText($file,$invalid)
        $failed=$false
        try { $null = & $reader -ConfigPath $file } catch { $failed=$true }
        if (-not $failed) { throw 'Invalid configuration did not fail preflight.' }
    }
    'PASS: first install, enabled/disabled, nested values, missing section, invalid configuration.'
} finally {
    if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) }
}
