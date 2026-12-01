. (Join-Path $PSScriptRoot 'Invoke-DeviceControlGraph.ps1')
$fixture = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'pages.json') | ConvertFrom-Json -AsHashtable
$pageCount = 0

function New-GraphBrowserCredential($Tenant) {
    if ($Tenant -cne '11111111-1111-1111-1111-111111111111') { throw 'Incorrect tenant.' }
    return 'fixture credential'
}

function Get-GraphAccessToken($Credential, $Scope) {
    if ($Credential -cne 'fixture credential' -or $Scope -cnotin $fixture.scopes) { throw 'Bad auth plan.' }
    return 'fixture bearer sentinel'
}

function Send-GraphPage($Client, $Plan, $Uri, $Token) {
    $script:pageCount++
    if ($script:pageCount -gt 2 -or $Token -cne 'fixture bearer sentinel') { throw 'Unexpected request.' }

    if ($Uri.AbsolutePath -ceq '/v1.0/security/runHuntingQuery') {
        if ($script:pageCount -ne 1 -or $Plan.Method.Method -cne 'POST' -or $Plan.Scope -cne $fixture.scopes[0]) {
            throw 'Unexpected hunting plan.'
        }
        $body = ConvertFrom-Json $Plan.Body -AsHashtable
        if ($body.Query -cne $fixture.query -or $body.Timespan -cne 'P1D') { throw 'Damaged query.' }
        return @{ Status = 200; Body = $fixture.hunting }
    }

    if ($Plan.Method.Method -cne 'GET' -or $Plan.Scope -cne $fixture.scopes[1] -or $null -ne $Plan.Body) {
        throw 'Unexpected Intune plan.'
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies') {
        if ($Uri.Query -ceq '') { return @{ Status = 200; Body = $fixture.first } }
        if ($Uri.Query -ceq '?%24skiptoken=second') { return @{ Status = 200; Body = $fixture.second } }
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies/blocked/settings') {
        if ($script:pageCount -eq 1) { return @{ Status = 200; Body = $fixture.foreignLink } }
        # A successful second response would reveal unintended navigation in the caller test.
        return @{ Status = 200; Body = $fixture.second }
    }
    if ($Uri.AbsolutePath -ceq '/v1.0/deviceManagement/deviceConfigurations/denied') {
        if ($script:pageCount -eq 1) { return @{ Status = 403; Body = $Token } }
        return @{ Status = 200; Body = '{}' }
    }
    throw 'Unexpected route.'
}

[Console]::Error.WriteLine('fixture stderr sentinel')
Invoke-GraphStdio
