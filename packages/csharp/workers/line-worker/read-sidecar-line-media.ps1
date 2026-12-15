#Requires -Version 5.1
param([Parameter(Mandatory)][string]$ConfigPath)

if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { return }
try {
    $config = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 -ErrorAction Stop |
        ConvertFrom-Json -ErrorAction Stop
    if ($config -isnot [pscustomobject]) { throw 'Invalid root.' }
    $section = $config.PSObject.Properties['LineMedia']
    if ($null -eq $section) { return }
    if ($section.Value -isnot [pscustomobject]) { throw 'Invalid section.' }
    return $section.Value
} catch {
    # JSON parser exceptions can include configuration values.
    throw 'Cannot preserve existing LineMedia configuration. Check the production configuration before restarting.'
}
