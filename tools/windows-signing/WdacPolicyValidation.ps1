function Assert-BricksWdacBasePolicy {
    param([string]$BasePolicyId)

    $id = [Guid]::Empty
    if (-not [Guid]::TryParse($BasePolicyId, [ref]$id) -or $id -eq [Guid]::Empty) {
        throw 'Provide the GUID of an administrator-managed WDAC base policy that allows supplemental policies.'
    }
    if ($id -in @(
        [Guid]'0283ac0f-fff1-49ae-ada1-8a933130cad6',
        [Guid]'1283ac0f-fff1-49ae-ada1-8a933130cad6'
    )) {
        throw 'Smart App Control built-in policies do not provide a supported per-app allow list. A supplemental policy file or a self-signed development certificate does not establish permission to run. Use an appropriate development/test environment or an administrator-managed WDAC base policy.'
    }
}

function Assert-BricksWdacEnforced {
    param([object[]]$Policies, [string]$PolicyId)

    $policy = @($Policies | Where-Object { [Guid]$_.PolicyID -eq [Guid]$PolicyId })
    if ($policy.Count -ne 1 -or [string]$policy[0].IsEnforced -ne 'True' -or [string]$policy[0].IsAuthorized -ne 'True') {
        throw "WDAC policy $PolicyId is not confirmed authorized and enforced. Presence on disk is not sufficient."
    }
}
