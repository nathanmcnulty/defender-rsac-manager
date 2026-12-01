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

function New-FixturePage($Body, $Status = 200) {
    return @{ Status = $Status; Body = $Body; Bytes = [Text.Encoding]::UTF8.GetByteCount($Body) }
}

function Send-GraphPage($Client, $Plan, $Uri, $Token) {
    $script:pageCount++
    if ($script:pageCount -gt 5 -or $Token -cne 'fixture bearer sentinel') { throw 'Unexpected request.' }

    if ($Uri.AbsolutePath -ceq '/v1.0/security/runHuntingQuery') {
        if ($script:pageCount -ne 1 -or $Plan.Method.Method -cne 'POST' -or $Plan.Scope -cne $fixture.scopes[0]) {
            throw 'Unexpected hunting plan.'
        }
        $body = ConvertFrom-Json $Plan.Body -AsHashtable
        if ($body.Query -cne $fixture.query -or $body.Timespan -cne 'P1D') { throw 'Damaged query.' }
        return New-FixturePage $fixture.hunting
    }

    if ($Plan.Method.Method -cne 'GET' -or $Plan.Scope -cne $fixture.scopes[1] -or $null -ne $Plan.Body) {
        throw 'Unexpected Intune plan.'
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies') {
        if ($Uri.Query -ceq '') { return New-FixturePage $fixture.first }
        if ($Uri.Query -ceq '?%24skiptoken=second') { return New-FixturePage $fixture.second }
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies/blocked/settings') {
        if ($script:pageCount -eq 1) { return New-FixturePage $fixture.foreignLink }
        # A successful second response would reveal unintended navigation in the caller test.
        return New-FixturePage $fixture.second
    }
    if ($Uri.AbsolutePath -ceq '/v1.0/deviceManagement/deviceConfigurations/denied') {
        if ($script:pageCount -eq 1) { return New-FixturePage $Token 403 }
        return New-FixturePage '{}'
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies/oversized/settings') {
        if ($script:pageCount -eq 1) {
            return New-FixturePage '{"value":[{"id":"sentinel"}],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceManagement/configurationPolicies/oversized/settings?$skip=2"}'
        }
        $content = [Net.Http.StreamContent]::new([IO.MemoryStream]::new([byte[]]::new($maxPageBytes + 1)))
        try {
            $body = Read-GraphBody $content ([Threading.CancellationToken]::None)
            if ($body.TooLarge) { return @{ Status = 200; TooLarge = $true } }
            throw 'Oversized body was accepted.'
        } finally {
            $content.Dispose()
        }
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies/aggregate/settings') {
        $next = $script:pageCount + 1
        $padding = 'x' * ($maxPageBytes - 256)
        $body = '{"value":[{"id":"sentinel","padding":"' + $padding +
            '"}],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceManagement/configurationPolicies/aggregate/settings?$skip=' + $next + '"}'
        return New-FixturePage $body
    }
    throw 'Unexpected route.'
}

# Use a single stdin read so the same fixture exercises the actual stdio writer.
$inputJson = [Console]::In.ReadToEnd()
$request = ConvertFrom-Json $inputJson -AsHashtable
if ($request['resourceId'] -ceq 'stdout-overflow') {
    $chunk = 'sentinel' * 1024
    for ($index = 0; $index -le 1024; $index++) { [Console]::Out.Write($chunk) }
    Start-Sleep -Seconds 60
}
if ($request['resourceId'] -ceq 'cancel-after-start') {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $start.UseShellExecute = $false
    foreach ($arg in @('-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 60')) {
        $start.ArgumentList.Add($arg)
    }
    $browser = [Diagnostics.Process]::Start($start)
    try {
        [IO.File]::WriteAllText($request['query'], "$PID,$($browser.Id)")
        Start-Sleep -Seconds 60
    } finally {
        $browser.Dispose()
    }
}

[Console]::Error.WriteLine('fixture stderr sentinel')
Invoke-GraphStdio $inputJson
