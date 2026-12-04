. (Join-Path $PSScriptRoot 'Invoke-DeviceControlGraph.ps1')

# Resolve the real wire request without creating a credential, token, or HTTP client.
$request = ConvertFrom-Json -InputObject ([Console]::In.ReadToEnd()) -AsHashtable -Depth 8 -NoEnumerate
$plan = Resolve-GraphRequest $request
$body = ConvertTo-Json -InputObject @{ operation = $request['operation']; plan = $plan } -Depth 6 -Compress
[Console]::Out.WriteLine((ConvertTo-Json -InputObject @{ version = 1; code = 'Ok'; body = $body } -Compress))
