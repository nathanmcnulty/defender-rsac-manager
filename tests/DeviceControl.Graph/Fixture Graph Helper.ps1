. (Join-Path $PSScriptRoot 'Invoke-DeviceControlGraph.ps1')
$fixture = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'pages.json') | ConvertFrom-Json -AsHashtable
$pageCount = 0
$credentialCount = 0
$tokenCount = 0

function New-GraphBrowserCredential($Tenant) {
    if (++$script:credentialCount -ne 1) { throw 'Repeated authentication.' }
    if ($Tenant -cne '11111111-1111-1111-1111-111111111111') { throw 'Incorrect tenant.' }
    return 'fixture credential'
}

function Get-GraphAccessToken($Credential, $Scope) {
    if (++$script:tokenCount -ne 1) { throw 'Repeated token acquisition.' }
    if ($Credential -cne 'fixture credential' -or $Scope -cnotin $fixture.scopes) { throw 'Bad auth plan.' }
    return 'fixture bearer sentinel'
}

function New-FixturePage($Body, $Status = 200) {
    return @{ Status = $Status; Body = $Body; Bytes = [Text.Encoding]::UTF8.GetByteCount($Body) }
}

function New-FixtureProfilePage($Id) {
    if ($Id -ceq 'profile-malformed') { return New-FixturePage '{"nested":' }
    $depth = if ($Id -ceq 'profile-depth-65') { 65 } else { 64 }
    return New-FixturePage (('{"nested":' * $depth) + '"leaf"' + ('}' * $depth))
}

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

public sealed class FixturePageHandler : HttpMessageHandler
{
    private readonly HttpContent content;

    public FixturePageHandler(HttpContent content) => this.content = content;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
}

public sealed class InterruptedPageStream : MemoryStream
{
    public InterruptedPageStream() : base(new byte[8192]) { }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
    {
        if (Position == Length)
            throw new IOException("fixture unread body sentinel");

        return base.ReadAsync(buffer, offset, count, token);
    }
}
'@

$sendGraphPage = ${function:Send-GraphPage}

function Send-FixtureStream($Stream, $Plan, $Uri, $Token, $ByteLimit) {
    $content = [Net.Http.StreamContent]::new($Stream)
    $client = [Net.Http.HttpClient]::new([FixturePageHandler]::new($content))
    try {
        return & $sendGraphPage $client $Plan $Uri $Token $ByteLimit
    } finally {
        $client.Dispose()
    }
}

function Send-GraphPage($Client, $Plan, $Uri, $Token, $ByteLimit) {
    $script:pageCount++
    if ($request['operation'] -ceq 'ReadWindowsProfileBundle') {
        return Send-FixtureBundlePage $Plan $Uri $Token $ByteLimit
    }
    if ($Token -cne 'fixture bearer sentinel') { throw 'Unexpected token.' }
    $id = $request['resourceId']
    if ($id -cin @('pages-terminal', 'pages-fresh', 'pages-cycle')) {
        $expected = if ($pageCount -eq 1) { '' } else { '?$skip=' + $pageCount }
        if ($pageCount -gt 100 -or $Uri.Query -cne $expected) { throw 'Unexpected page request.' }
        $body = '{"value":[{"id":' + $pageCount + '}]}'
        if ($pageCount -lt 100 -or $id -cne 'pages-terminal') {
            $next = if ($pageCount -eq 100 -and $id -ceq 'pages-cycle') { 2 } else { $pageCount + 1 }
            $body = $body.TrimEnd('}') + ',"@odata.nextLink":"https://graph.microsoft.com' + $Plan.Path + '?$skip=' + $next + '"}'
        }
        return New-FixturePage $body
    }
    if ($script:pageCount -gt 5) { throw 'Unexpected request.' }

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
    if ($request['resourceId'] -clike 'duplicate-page-*') {
        if ($pageCount -gt 1) { return New-FixturePage $fixture.second }
        $firstLink = 'https://graph.microsoft.com' + $Plan.Path + '?$skip=first'
        $secondLink = 'https://graph.microsoft.com' + $Plan.Path + '?$skip=second'
        $body = switch -CaseSensitive ($request['resourceId']) {
            'duplicate-page-value-first' { '{"value":[{"id":"sentinel-first"}],"value":[{"id":"sentinel-second"}]}' }
            'duplicate-page-value-second' { '{"value":[{"id":"sentinel-second"}],"value":[{"id":"sentinel-first"}]}' }
            'duplicate-page-link-first' { '{"value":[],"@odata.nextLink":"' + $firstLink + '","@odata.nextLink":"' + $secondLink + '"}' }
            'duplicate-page-link-second' { '{"value":[],"@odata.nextLink":"' + $secondLink + '","@odata.nextLink":"' + $firstLink + '"}' }
            'duplicate-page-metadata' { '{"value":[],"metadata":1,"m\u0065tadata":2}' }
            default { throw 'Unexpected duplicate fixture.' }
        }
        return New-FixturePage $body
    }
    if ($id -cin @('http-invalid-utf8', 'http-valid-utf8')) {
        $body = '{"value":[{"id":"sentinel-é"}]}'
        $bytes = [Text.Encoding]::UTF8.GetBytes($body)
        if ($id -ceq 'http-invalid-utf8') { $bytes[[Array]::IndexOf($bytes, [byte]0xC3)] = 0xFF }
        return Send-FixtureStream ([IO.MemoryStream]::new($bytes)) $Plan $Uri $Token $ByteLimit
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies') {
        if ($Uri.Query -ceq '') { return New-FixturePage $fixture.first }
        if ($Uri.Query -ceq '?%24skiptoken=second') { return New-FixturePage $fixture.second }
    }
    if ($request['resourceId'] -cin @('profile-depth-64', 'profile-depth-65', 'profile-malformed') -and
        $Uri.PathAndQuery -ceq "/beta/deviceManagement/configurationPolicies/$($request['resourceId'])") {
        return New-FixtureProfilePage $request['resourceId']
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
        return Send-FixtureStream ([IO.MemoryStream]::new([byte[]]::new($maxPageBytes + 1))) $Plan $Uri $Token $ByteLimit
    }
    if ($Uri.AbsolutePath -ceq '/beta/deviceManagement/configurationPolicies/aggregate/settings') {
        # Four full pages exhaust the budget. A second read on the fifth page throws.
        if ($script:pageCount -eq 5) {
            return Send-FixtureStream ([InterruptedPageStream]::new()) $Plan $Uri $Token $ByteLimit
        }
        $next = $script:pageCount + 1
        $body = '{"value":[{"id":"sentinel"}],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceManagement/configurationPolicies/aggregate/settings?$skip=' + $next + '"}'
        $bytes = [Text.Encoding]::UTF8.GetBytes($body.PadRight($maxPageBytes))
        return Send-FixtureStream ([IO.MemoryStream]::new($bytes)) $Plan $Uri $Token $ByteLimit
    }
    throw 'Unexpected route.'
}

function Send-FixtureBundlePage($Plan, $Uri, $Token, $ByteLimit) {
    $id = $request['resourceId']
    $path = "/beta/deviceManagement/configurationPolicies/$id"
    if ($credentialCount -ne 1 -or $tokenCount -ne 1 -or $Token -cne 'fixture bearer sentinel' -or
        $Plan.Tenant -cne $request['tenantId'] -or $Plan.Method.Method -cne 'GET' -or $null -ne $Plan.Body -or
        $Plan.Scope -cne $fixture.scopes[1] -or $Uri.IdnHost -cne 'graph.microsoft.com' -or $Uri.Scheme -cne 'https') {
        throw 'Unexpected bundle request.'
    }

    if ($pageCount -eq 1 -and $Uri.PathAndQuery -ceq $path) {
        if ($id -cin @('profile-depth-64', 'profile-depth-65', 'profile-malformed')) {
            return New-FixtureProfilePage $id
        }
        $body = '{"id":"sentinel-profile"}'
    } elseif ($pageCount -eq $(if ($id -ceq 'bundle-terminal') { 100 } else { 4 }) -and
        $id -cnotin @('bundle-pages', 'bundle-bytes', 'bundle-cycle') -and $Uri.PathAndQuery -ceq "$path/assignments") {
        if ($id -ceq 'bundle-denied') { return New-FixturePage $Token 403 }
        if ($id -cmatch '^bundle-cancel-[a-f0-9]{32}$') {
            Wait-FixtureCancellation (Join-Path ([IO.Path]::GetTempPath()) ($id + '.signal'))
            throw 'Cancellation did not stop the helper.'
        }
        $body = '{"value":[{"id":"assignment"}]}'
    } elseif ($Uri.AbsolutePath -ceq "$path/settings") {
        $skip = $pageCount - 2
        $expected = if ($skip -eq 0) { '' } else { '?$skip=' + $skip }
        if ($Uri.Query -cne $expected) { throw 'Unexpected bundle pagination.' }
        $next = "$path/settings"
        if ($id -ceq 'bundle-alias') { $next = "$path/./settings" }
        $body = '{"value":[{"id":"setting-' + $skip + '"}]}'
        if ($skip -eq 0 -or $id -cin @('bundle-pages', 'bundle-cycle') -or
            ($id -ceq 'bundle-terminal' -and $pageCount -lt 99) -or ($id -ceq 'bundle-bytes' -and $skip -eq 1)) {
            $nextSkip = if ($id -ceq 'bundle-cycle' -and $pageCount -eq 100) { 1 } else { $skip + 1 }
            $body = $body.TrimEnd('}') + ',"@odata.nextLink":"https://graph.microsoft.com' + $next + '?$skip=' + $nextSkip + '"}'
        }
        if ($pageCount -gt 100) { throw 'Exceeded bundle request budget.' }
    } else {
        throw 'Unexpected bundle route.'
    }
    if ($id -ceq 'bundle-bytes') {
        $bytes = [Text.Encoding]::UTF8.GetBytes($body.PadRight($maxPageBytes))
        return Send-FixtureStream ([IO.MemoryStream]::new($bytes)) $Plan $Uri $Token $ByteLimit
    }
    return New-FixturePage $body
}

function Wait-FixtureCancellation($Signal) {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $start.UseShellExecute = $false
    foreach ($arg in @('-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 60')) {
        $start.ArgumentList.Add($arg)
    }
    $browser = [Diagnostics.Process]::Start($start)
    try {
        [IO.File]::WriteAllText($Signal, "$PID,$($browser.Id)")
        Start-Sleep -Seconds 60
    } finally {
        $browser.Dispose()
    }
}

# Use a single stdin read so the same fixture exercises the actual stdio writer.
$inputJson = [Console]::In.ReadToEnd()
$request = ConvertFrom-Json $inputJson -AsHashtable
$output = switch -CaseSensitive ($request['resourceId']) {
    'stdout-duplicate-version' { '{"version":2,"version":1,"code":"Ok","body":"{}"}' }
    'stdout-duplicate-code' { '{"version":1,"code":"RequestFailed","code":"Ok","body":"{}"}' }
    'stdout-duplicate-code-reversed' { '{"version":1,"code":"Ok","code":"RequestFailed","body":"{}"}' }
    'stdout-duplicate-body' { '{"version":1,"code":"Ok","body":"{\"id\":\"sentinel\"}","b\u006fdy":"{}"}' }
    'stdout-duplicate-status' { '{"version":1,"code":"GraphRejected","status":404,"status":403}' }
    'stdout-duplicate-extra' { '{"version":1,"code":"Ok","body":"{}","extra":1,"extra":2}' }
    'stdout-invalid-utf8' { '{"version":1,"code":"Ok","body":"{\"id\":\"sentinel-é\"}"}' }
    'stdout-valid-utf8' { '{"version":1,"code":"Ok","body":"{\"id\":\"sentinel-é\"}"}' }
}
if ($null -ne $output) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($output)
    if ($request['resourceId'] -ceq 'stdout-invalid-utf8') { $bytes[[Array]::IndexOf($bytes, [byte]0xC3)] = 0xFF }
    [Console]::OpenStandardOutput().Write($bytes, 0, $bytes.Length)
    exit
}
if ($request['resourceId'] -ceq 'stdout-malformed') {
    [Console]::Out.WriteLine('{"version":1,"code":"Ok","body":"{\"nested\":"}')
    exit
}
if ($request['resourceId'] -ceq 'stdout-too-deep') {
    # Bypass Graph page validation to exercise the decoder's own depth limit.
    $body = (New-FixtureProfilePage 'profile-depth-65').Body
    if ($request['operation'] -ceq 'ReadWindowsProfileBundle') {
        $body = '{"profile":' + $body + ',"settings":{"value":[]},"assignments":{"value":[]}}'
    }
    [Console]::Out.WriteLine((ConvertTo-Json @{ version = 1; code = 'Ok'; body = $body } -Compress))
    exit
}
if ($request['resourceId'] -ceq 'stdout-overflow') {
    $chunk = 'sentinel' * 1024
    for ($index = 0; $index -le 1024; $index++) { [Console]::Out.Write($chunk) }
    Start-Sleep -Seconds 60
}
if ($request['resourceId'] -ceq 'cancel-after-start') {
    Wait-FixtureCancellation $request['query']
}

[Console]::Error.WriteLine('fixture stderr sentinel')
Invoke-GraphStdio $inputJson
if ($request['resourceId'] -clike 'duplicate-page-*' -and $pageCount -ne 1) {
    throw 'Expected exactly one request for an ambiguous collection page.'
}
if (($request['resourceId'] -clike 'pages-*' -or $request['resourceId'] -cin @('bundle-pages', 'bundle-cycle', 'bundle-terminal')) -and
    $pageCount -ne 100) {
    throw 'Expected exactly 100 requests at the pagination boundary.'
}
