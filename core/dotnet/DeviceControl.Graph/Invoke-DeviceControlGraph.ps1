#requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Resolve-GraphRequest($Request) {
    $tenant = [guid]::Empty
    if ($Request -isnot [System.Collections.IDictionary] -or $Request['version'] -isnot [long] -or $Request['version'] -ne 1 -or
        $Request['tenantId'] -isnot [string] -or
        -not [guid]::TryParseExact($Request['tenantId'], 'D', [ref]$tenant) -or $tenant -eq [guid]::Empty) {
        throw 'Invalid tenant or protocol version.'
    }
    foreach ($key in $Request.Keys) {
        if ($key -cnotin @('version', 'tenantId', 'operation', 'resourceId', 'query', 'timespan')) {
            throw 'Unknown request field.'
        }
    }

    $operation = $Request['operation']
    $id = $Request['resourceId']
    $query = $Request['query']
    $timespan = $Request['timespan']
    if ($operation -isnot [string]) { throw 'Operation required.' }
    if ($operation -ceq 'RunHuntingQuery') {
        if ($null -ne $id -or $query -isnot [string] -or [string]::IsNullOrWhiteSpace($query) -or
            ($null -ne $timespan -and ($timespan -isnot [string] -or [string]::IsNullOrWhiteSpace($timespan)))) {
            throw 'Invalid hunting fields.'
        }
        $body = @{ Query = $query }
        if ($null -ne $timespan) { $body.Timespan = $timespan }
        return @{
            Tenant = $tenant.ToString('D')
            Scope = 'https://graph.microsoft.com/ThreatHunting.Read.All'
            Method = [System.Net.Http.HttpMethod]::Post
            Path = '/v1.0/security/runHuntingQuery'
            Body = ConvertTo-Json -InputObject $body -Compress
            Collection = $false
        }
    }

    if ($null -ne $query -or $null -ne $timespan) { throw 'Unexpected hunting fields.' }
    if ($operation -ceq 'ListWindowsProfiles') {
        if ($null -ne $id) { throw 'Unexpected resource ID.' }
    } elseif ($id -isnot [string] -or $id -cnotmatch '\A[A-Za-z0-9_-]{1,128}\z') {
        throw 'Invalid resource ID.'
    }

    if ($operation -ceq 'ReadWindowsProfileBundle') {
        # Expand only these fixed GETs. The caller supplies a single tenant and profile ID.
        $plans = foreach ($read in @('ReadWindowsProfile', 'ReadWindowsProfileSettings', 'ReadWindowsProfileAssignments')) {
            Resolve-GraphRequest @{ version = [long]1; tenantId = $Request['tenantId']; operation = $read; resourceId = $id }
        }
        return @{ Tenant = $plans[0].Tenant; Scope = $plans[0].Scope; Plans = $plans }
    }

    $path = switch -CaseSensitive -Exact ($operation) {
        'ListWindowsProfiles' { '/beta/deviceManagement/configurationPolicies' }
        'ReadWindowsProfile' { "/beta/deviceManagement/configurationPolicies/$id" }
        'ReadWindowsProfileSettings' { "/beta/deviceManagement/configurationPolicies/$id/settings" }
        'ReadWindowsProfileAssignments' { "/beta/deviceManagement/configurationPolicies/$id/assignments" }
        'ReadWindowsReusableGroup' { "/beta/deviceManagement/reusablePolicySettings/$id" }
        'ListReferencingProfiles' { "/beta/deviceManagement/reusablePolicySettings/$id/referencingConfigurationPolicies" }
        'ReadMacCustomConfiguration' { "/v1.0/deviceManagement/deviceConfigurations/$id" }
        'ReadMacCustomConfigurationAssignments' { "/v1.0/deviceManagement/deviceConfigurations/$id/assignments" }
        default { throw 'Unsupported operation.' }
    }

    return @{
        Tenant = $tenant.ToString('D')
        Scope = 'https://graph.microsoft.com/DeviceManagementConfiguration.Read.All'
        Method = [System.Net.Http.HttpMethod]::Get
        Path = $path
        Body = $null
        Collection = $operation -cin @('ListWindowsProfiles', 'ReadWindowsProfileSettings',
            'ReadWindowsProfileAssignments', 'ListReferencingProfiles', 'ReadMacCustomConfigurationAssignments')
    }
}

function New-GraphBrowserCredential($Tenant) {
    Import-Module Microsoft.Graph.Authentication -MinimumVersion 2.37.0 -ErrorAction Stop
    $sdk = [AppDomain]::CurrentDomain.GetAssemblies().Where({
        $_.GetName().Name -eq 'Microsoft.Graph.Authentication.Core'
    }, 'First')[0]
    $loader = [System.Runtime.Loader.AssemblyLoadContext]::GetLoadContext($sdk)
    $identity = $loader.LoadFromAssemblyName('Azure.Identity')
    $options = [Activator]::CreateInstance($identity.GetType('Azure.Identity.InteractiveBrowserCredentialOptions', $true))
    $options.AuthorityHost = [uri]'https://login.microsoftonline.com/'
    $options.ClientId = '14d82eec-204b-4c2f-b7e8-296a70dab67e'
    $options.TenantId = $Tenant
    $options.RedirectUri = [uri]'http://localhost'
    $options.Diagnostics.IsLoggingEnabled = $false
    $options.Diagnostics.IsLoggingContentEnabled = $false
    return [Activator]::CreateInstance($identity.GetType('Azure.Identity.InteractiveBrowserCredential', $true),
        [object[]]@($options))
}

function Get-GraphAccessToken($Credential, $Scope) {
    $loader = [System.Runtime.Loader.AssemblyLoadContext]::GetLoadContext($Credential.GetType().Assembly)
    $azureCore = $loader.LoadFromAssemblyName('Azure.Core')
    $contextType = $azureCore.GetType('Azure.Core.TokenRequestContext', $true)
    $context = $contextType::new([string[]]@($Scope))
    return $Credential.GetTokenAsync($context, [System.Threading.CancellationToken]::None).AsTask().GetAwaiter().GetResult().Token
}

$maxPageBytes = 1MB
$maxCollectionBytes = 4MB
$maxOutputBytes = 8MB
$maxRequests = 100
$strictUtf8 = [Text.UTF8Encoding]::new($false, $true)

function Read-GraphBody($Content, $CancellationToken, $ByteLimit) {
    $stream = $Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    $body = [IO.MemoryStream]::new()
    try {
        $buffer = [byte[]]::new(8192)
        while (($count = $stream.ReadAsync($buffer, 0, $buffer.Length, $CancellationToken).GetAwaiter().GetResult()) -gt 0) {
            if ($count -gt ($ByteLimit - $body.Length)) {
                return @{ TooLarge = $true }
            }
            $body.Write($buffer, 0, $count)
        }
        $text = $strictUtf8.GetString($body.GetBuffer(), 0, [int]$body.Length)
        return @{ TooLarge = $false; Text = $text.TrimStart([char]0xFEFF); Bytes = $body.Length }
    } finally {
        $body.Dispose()
    }
}

function Send-GraphPage($Client, $Plan, $Uri, $Token, $ByteLimit) {
    $message = [System.Net.Http.HttpRequestMessage]::new($Plan.Method, $Uri)
    $timeout = [System.Threading.CancellationTokenSource]::new($Client.Timeout)
    try {
        $message.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Token)
        if ($null -ne $Plan.Body) {
            $message.Content = [System.Net.Http.StringContent]::new($Plan.Body, [Text.Encoding]::UTF8, 'application/json')
        }
        $response = $Client.SendAsync($message, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead,
            $timeout.Token).GetAwaiter().GetResult()
        try {
            $status = [int]$response.StatusCode
            if (-not $response.IsSuccessStatusCode) { return @{ Status = $status } }
            $body = Read-GraphBody $response.Content $timeout.Token $ByteLimit
            if ($body.TooLarge) { return @{ Status = $status; TooLarge = $true } }
            return @{ Status = $status; Body = $body.Text; Bytes = $body.Bytes }
        } finally {
            $response.Dispose()
        }
    } finally {
        $timeout.Dispose()
        $message.Dispose()
    }
}

function Invoke-GraphPlan($Client, $Plan, $Token, $Budget = $null) {
    $uri = [uri]("https://graph.microsoft.com" + $Plan.Path)
    $visited = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $collection = [Text.StringBuilder]::new('{"value":[')
    $hasRows = $false
    $remainingCollectionBytes = $maxCollectionBytes
    do {
        if ($visited.Contains($uri.AbsoluteUri)) {
            throw 'Invalid pagination sequence.'
        }
        if ($visited.Count -ge $maxRequests) { return @{ code = 'ResponseTooLarge' } }
        $byteLimit = $maxPageBytes
        if ($Plan.Collection) { $byteLimit = [Math]::Min($byteLimit, $remainingCollectionBytes) }
        if ($null -ne $Budget) {
            if ($Budget.Pages -le 0 -or $Budget.Bytes -le 0) { return @{ code = 'ResponseTooLarge' } }
            $Budget.Pages--
            $byteLimit = [Math]::Min($byteLimit, $Budget.Bytes)
        }
        $null = $visited.Add($uri.AbsoluteUri)
        $page = Send-GraphPage $Client $Plan $uri $Token $byteLimit
        if ($page.Status -lt 200 -or $page.Status -ge 300) {
            return @{ code = 'GraphRejected'; status = $page.Status }
        }
        if ($page['TooLarge']) { return @{ code = 'ResponseTooLarge' } }
        if ($null -ne $Budget) { $Budget.Bytes -= $page.Bytes }
        if ($Plan.Collection) {
            $remainingCollectionBytes -= $page.Bytes
        }
        $document = [System.Text.Json.JsonDocument]::Parse([string]$page.Body)
        try {
            if ($document.RootElement.ValueKind -ne 'Object') { throw 'Expected a JSON object.' }
            if (-not $Plan.Collection) {
                return @{ code = 'Ok'; body = $page.Body }
            }
            $fields = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($field in $document.RootElement.EnumerateObject()) {
                if (-not $fields.Add($field.Name)) { throw 'Duplicate Graph collection field.' }
            }
            foreach ($row in $document.RootElement.GetProperty('value').EnumerateArray()) {
                if ($hasRows) { $null = $collection.Append(',') }
                $null = $collection.Append($row.GetRawText())
                $hasRows = $true
            }
            $nextLink = [System.Text.Json.JsonElement]::new()
            if (-not $document.RootElement.TryGetProperty('@odata.nextLink', [ref]$nextLink)) { break }
            $link = $nextLink.GetString()
            if ($null -ne $Budget -and
                -not $link.StartsWith("https://graph.microsoft.com$($Plan.Path)?", [StringComparison]::Ordinal)) {
                throw 'Unexpected Graph continuation.'
            }
            $uri = [uri]::new($link, [UriKind]::Absolute)
            if ($uri.Scheme -cne 'https' -or $uri.IdnHost -cne 'graph.microsoft.com' -or
                -not $uri.IsDefaultPort -or $uri.UserInfo -or $uri.Fragment -or
                $uri.AbsolutePath -cne $Plan.Path -or $uri.Query -cnotmatch '\A\?(\$|%24)(skiptoken|skip)=([^&#]+)\z') {
                throw 'Unexpected Graph continuation.'
            }
        } finally {
            $document.Dispose()
        }
    } while ($true)

    return @{ code = 'Ok'; body = $collection.Append(']}').ToString() }
}

function Invoke-GraphProfileBundle($Client, $Plans, $Token) {
    $budget = @{ Bytes = $maxCollectionBytes; Pages = $maxRequests }
    $parts = [System.Collections.Generic.List[string]]::new()
    foreach ($plan in $Plans) {
        $result = Invoke-GraphPlan $Client $plan $Token $budget
        if ($result.code -cne 'Ok') { return $result }
        $parts.Add($result.body)
    }
    return @{ code = 'Ok'; body = '{"profile":' + $parts[0] + ',"settings":' + $parts[1] +
        ',"assignments":' + $parts[2] + '}' }
}

function Invoke-GraphHelper($InputJson) {
    try {
        $request = ConvertFrom-Json -InputObject $InputJson -AsHashtable -Depth 8 -NoEnumerate
        $plan = Resolve-GraphRequest $request
    } catch {
        return @{ code = 'InvalidRequest' }
    }
    try {
        $credential = New-GraphBrowserCredential $plan.Tenant
    } catch {
        return @{ code = 'Unavailable' }
    }
    try {
        $token = Get-GraphAccessToken $credential $plan.Scope
    } catch {
        return @{ code = 'AuthenticationFailed' }
    }

    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    try {
        if ($plan.ContainsKey('Plans')) {
            return Invoke-GraphProfileBundle $client $plan.Plans $token
        }
        return Invoke-GraphPlan $client $plan $token
    } catch {
        return @{ code = 'RequestFailed' }
    } finally {
        $client.Dispose()
    }
}

function Invoke-GraphStdio([string]$InputJson) {
    $utf8 = [Text.UTF8Encoding]::new($false)
    [Console]::InputEncoding = $utf8
    [Console]::OutputEncoding = $utf8
    if (-not $PSBoundParameters.ContainsKey('InputJson')) { $InputJson = [Console]::In.ReadToEnd() }
    $response = Invoke-GraphHelper $InputJson 2>$null 3>$null 4>$null 5>$null 6>$null
    $response.version = 1
    $output = ConvertTo-Json -InputObject $response -Compress
    if (($utf8.GetByteCount($output) + $utf8.GetByteCount([Environment]::NewLine)) -gt $maxOutputBytes) {
        $output = '{"version":1,"code":"ResponseTooLarge"}'
    }
    [Console]::Out.WriteLine($output)
}

if ($MyInvocation.InvocationName -ne '.') { Invoke-GraphStdio }
