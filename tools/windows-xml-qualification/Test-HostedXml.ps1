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
Write-Evidence 'Fixture: tools/windows-xml-qualification/Program.cs, WindowsPolicy.Import(groups, rules).Export()'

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
    Write-Evidence "MpCmdRun path: $mpPath"
    Write-Evidence "MpCmdRun file version: $($mpCommand.VersionInfo.FileVersion)"
} else {
    Write-Evidence "MpCmdRun unavailable at the selected Defender path: $mpPath"
}
if (!$mpCommand -or $mpCommand.PSIsContainer) {
    Write-Evidence 'SKIPPED: MpCmdRun is absent from the selected Defender path.'
    return
}
if (!$elevated) {
    Write-Evidence 'SKIPPED: the existing runner token lacks the effective administrator role required by Microsoft.'
    return
}

if (!(Get-Command dotnet -ErrorAction SilentlyContinue) -or
    !(dotnet --list-sdks | Where-Object { $_ -match '^8\.' })) {
    Write-Evidence 'SKIPPED: preinstalled .NET 8 SDK unavailable for fixture export.'
    return
}

$directory = Join-Path $env:RUNNER_TEMP ('device-control-xml-' + [guid]::NewGuid())
dotnet run --project (Join-Path $PSScriptRoot 'ExportFixture.csproj') --configuration Release -- $directory
if ($LASTEXITCODE -ne 0) { throw 'Synthetic fixture export failed.' }

$allPassed = $true
$cliRejectedCount = 0
$fixtures = [ordered]@{ 'Groups.xml' = '-Groups'; 'PolicyRules.xml' = '-Rules' }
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
    foreach ($line in $result.Diagnostics) { Write-Evidence "$file diagnostic: $line" }
    if ($result.Outcome -eq 'CliRejected') { $cliRejectedCount++ }
    if ($result.Outcome -ne 'Passed') {
        $allPassed = $false
    }
}

if ($allPassed) {
    Write-Evidence 'PASSED: hosted native parser validated both synthetic exports. Endpoint enforcement and lab qualification remain open.'
} elseif ($cliRejectedCount -eq $fixtures.Count) {
    Write-Evidence 'SKIPPED: the hosted MpCmdRun rejected the parser command for both exports.'
} else {
    Write-Evidence 'UNCONFIRMED: expected native validation evidence is missing for at least one export.'
    exit 1
}
exit 0
