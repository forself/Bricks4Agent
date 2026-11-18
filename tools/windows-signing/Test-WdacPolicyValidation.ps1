$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'WdacPolicyValidation.ps1')

function Expect-Rejection {
    param([scriptblock]$Action, [string]$Expected)
    $rejected = $false
    try { & $Action } catch { if ($_.Exception.Message -notlike "*$Expected*") { throw }; $rejected = $true }
    if (-not $rejected) { throw "Expected rejection containing: $Expected" }
}

$custom = '5f73246b-0087-4a71-9873-82866fbcd727'
Assert-BricksWdacBasePolicy $custom
Expect-Rejection { Assert-BricksWdacBasePolicy '' } 'administrator-managed'
Expect-Rejection { Assert-BricksWdacBasePolicy '{0283AC0F-FFF1-49AE-ADA1-8A933130CAD6}' } 'Smart App Control'
Expect-Rejection { Assert-BricksWdacBasePolicy '1283ac0f-fff1-49ae-ada1-8a933130cad6' } 'Smart App Control'
Assert-BricksWdacEnforced @([pscustomobject]@{PolicyID=$custom;IsEnforced=$true;IsAuthorized=$true}) $custom
foreach ($state in @(
    [pscustomobject]@{PolicyID=$custom;IsEnforced=$false;IsAuthorized=$true},
    [pscustomobject]@{PolicyID=$custom;IsEnforced=$true;IsAuthorized=$false},
    [pscustomobject]@{PolicyID=$custom;IsEnforced='False';IsAuthorized='True'}
)) { Expect-Rejection { Assert-BricksWdacEnforced @($state) $custom } 'not confirmed' }
Expect-Rejection { Assert-BricksWdacEnforced @() $custom } 'not confirmed'
Write-Output 'WDAC policy validation regression checks passed.'
