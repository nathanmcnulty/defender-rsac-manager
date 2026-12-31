$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (!$IsWindows -or $env:HOSTED_RUNNER -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'This qualification requires a GitHub-hosted Windows job.'
}

. (Join-Path $PSScriptRoot 'Get-HostedXmlResult.ps1')

function Write-Evidence([string] $Line) {
    Write-Host $Line
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ('- ' + $Line)
}

$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $commit -ne $env:GITHUB_SHA) {
    throw 'Checkout SHA did not match the triggering commit.'
}
Write-Evidence "Commit: $commit"
Write-Evidence "Runner: windows-2025, image $env:ImageVersion"
Write-Evidence 'Fixture: tools/windows-xml-qualification/Program.cs, legacy round trip, root-only PolicyGroups variant, and write-block starter'

$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
$elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Evidence "Existing token has effective administrator role: $elevated"

$platformRoot = Join-Path $env:ProgramData 'Microsoft\Windows Defender\Platform'
$platform = Get-ChildItem -LiteralPath $platformRoot -Directory -ErrorAction SilentlyContinue |
    Where-Object Name -Match '^\d+\.\d+\.\d+\.\d+(-\d+)?$' |
    Sort-Object -Property @{ Expression = { [version]($_.Name.Split('-')[0]) } },
        @{ Expression = { [int]($_.Name.Split('-')[1]) } } -Descending |
    Select-Object -First 1
$mpPath = if ($platform) { Join-Path $platform.FullName 'MpCmdRun.exe' }
    else { Join-Path $env:ProgramFiles 'Windows Defender\MpCmdRun.exe' }
$mpCommand = Get-Item -LiteralPath $mpPath -ErrorAction SilentlyContinue
if ($mpCommand -and !$mpCommand.PSIsContainer) {
    Write-Evidence "MpCmdRun file version: $($mpCommand.VersionInfo.FileVersion)"
} else {
    Write-Evidence "MpCmdRun unavailable in the installed Defender platform."
}
if (!$mpCommand -or $mpCommand.PSIsContainer) {
    Write-Evidence 'SKIPPED: MpCmdRun is absent from the selected Defender path.'
    return
}
if (!$elevated) {
    Write-Evidence 'SKIPPED: the existing runner token lacks the effective administrator role required by Microsoft.'
    return
}

$directory = Join-Path $env:RUNNER_TEMP ('device-control-xml-' + [guid]::NewGuid())
dotnet run --project (Join-Path $PSScriptRoot 'ExportFixture.csproj') --configuration Release -- $directory
if ($LASTEXITCODE -ne 0) { throw 'Synthetic fixture export failed.' }

$packagedHashes = [ordered]@{
    'packaged-b71eb2d/legacy-copy/Groups.xml' = 'a5272a831da32dd89417327e038926405b5ea5c981294957b2c2d9a3d7a871a7'
    'packaged-b71eb2d/legacy-copy/PolicyRules.xml' = '56f94268331a86dda56bfc1ccec149336ae4ad294e19b787cbaf27c7a1d0ad5a'
    'packaged-b71eb2d/reviewed-exception/Groups.xml' = '144621ac64fcce6126762c5b4c87a66dc071a8d0c1ddfc875dca6e99f7c5dd11'
    'packaged-b71eb2d/reviewed-exception/PolicyRules.xml' = '57f793d8f4baff75a58684daf5718472b863653f23ac872890f3c9c107e79305'
    'packaged-9ba3ba6/Groups.xml' = '0c42d02494f602922532810ade85d218f6d2abd1f2187e8dc85320fa73ee78b7'
    'packaged-9ba3ba6/PolicyRules.xml' = '844f82b9955d03ab78cd4cad3ff22e568a17ab1232b70c3fd35e0570330ba57d'
}
foreach ($packagedName in @('packaged-b71eb2d', 'packaged-9ba3ba6')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $packagedName) -Destination $directory -Recurse
}
foreach ($file in $packagedHashes.Keys) {
    $path = Join-Path $directory $file
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $packagedHashes[$file]) {
        throw "Packaged fixture does not match its retained export hash: $file"
    }
}
Write-Evidence 'Packaged fixture source: b71eb2d644dd411e0a529da3407384c820147f29, Linux native handoffs'
Write-Evidence 'Guided starter fixture source: 9ba3ba66a7e61074d712784dec6d918f56c094f7, Linux native handoff'

$allPassed = $true
$cliRejectedCount = 0
$fixtures = [ordered]@{
    'Groups.xml' = '-Groups'
    'PolicyRules.xml' = '-Rules'
    'modern-root/Groups.xml' = '-Groups'
    'starter/Groups.xml' = '-Groups'
    'starter/PolicyRules.xml' = '-Rules'
}
foreach ($file in $packagedHashes.Keys) {
    $fixtures[$file] = if ($file.EndsWith('/Groups.xml')) { '-Groups' } else { '-Rules' }
}
foreach ($file in $fixtures.Keys) {
    $path = Join-Path $directory $file
    Write-Evidence "$file SHA-256: $((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)"
    $mode = $fixtures[$file]
    try {
        $output = @(& $mpPath -DeviceControl -TestPolicyXml $path $mode 2>&1)
        $status = $LASTEXITCODE
    } catch {
        Write-Evidence "$file MpCmdRun launch failed ($($_.Exception.GetType().Name)). No parser exit status."
        $allPassed = $false
        continue
    }

    Write-Evidence "$file MpCmdRun exit status: $status"
    $result = Get-HostedXmlResult -Status $status -Mode $mode -Output $output
    Write-Evidence "$file parser result: $($result.Outcome)"
    foreach ($line in $result.Diagnostics) { Write-Evidence "$file diagnostic: $line" }
    if ($result.Outcome -eq 'CliRejected') { $cliRejectedCount++ }
    if ($result.Outcome -ne 'Passed') {
        $allPassed = $false
    }
}

if ($allPassed) {
    Write-Evidence 'PASSED: hosted native parser validated all synthetic XML inputs. Endpoint enforcement and lab qualification remain open.'
} elseif ($cliRejectedCount -eq $fixtures.Count) {
    Write-Evidence 'SKIPPED: the hosted MpCmdRun rejected the parser command for all synthetic exports.'
} else {
    Write-Evidence 'UNCONFIRMED: expected native validation evidence is missing for at least one export.'
    exit 1
}
exit 0
