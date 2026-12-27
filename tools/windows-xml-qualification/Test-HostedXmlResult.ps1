$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Get-HostedXmlResult.ps1')

$success = @('DC policy groups parsing succeeded', 'Groups verified with success', 'Has Group Dependency Loop: no')
$rulesSuccess = @('DC policy rules parsing succeeded', 'Rules verified with success')
$cli = 'ERROR: Invalid command line argument: -TestPolicyXml'
$policy = 'Policy value is not supported in C:\private\Groups.xml (0x80070057)'
$cases = @(
    @{ Name = 'successful parser'; Status = 0; Lines = $success; Expected = 'Passed' }
    @{ Name = 'group graph result missing'; Status = 0; Lines = $success[0..1]; Expected = 'Unconfirmed' }
    @{ Name = 'group cycle reported'; Status = 0; Lines = $success[0..1] + @('Has Group Dependency Loop: yes'); Expected = 'Unconfirmed' }
    @{ Name = 'conflicting group graph results'; Status = 0; Lines = $success + @('Has Group Dependency Loop: yes'); Expected = 'Unconfirmed' }
    @{ Name = 'successful rules parser'; Status = 0; Mode = '-Rules'; Lines = $rulesSuccess; Expected = 'Passed' }
    @{ Name = 'CLI rejects switch'; Status = 1; Lines = @($cli, '0x80070057'); Expected = 'CliRejected' }
    @{ Name = 'CLI lacks parser command'; Status = 1; Lines = @('TestPolicyXml is not supported.'); Expected = 'CliRejected' }
    @{ Name = 'policy rejected'; Status = 1; Lines = @($policy); Expected = 'Unconfirmed' }
    @{ Name = 'ambiguous failure'; Status = 1; Lines = @('Not supported'); Expected = 'Unconfirmed' }
    @{ Name = 'CLI and policy diagnostics'; Status = 1; Lines = @($cli, $policy); Expected = 'Unconfirmed' }
    @{ Name = 'CLI and parser failure'; Status = 1; Lines = @($cli, 'DC policy groups parsing failed'); Expected = 'Unconfirmed' }
    @{ Name = 'CLI and success markers'; Status = 1; Lines = @($cli) + $success; Expected = 'Unconfirmed' }
    @{ Name = 'CLI rejection with zero exit'; Status = 0; Lines = @($cli); Expected = 'Unconfirmed' }
    @{ Name = 'conflicting parser markers'; Status = 0; Lines = $success + @('DC policy groups parsing failed'); Expected = 'Unconfirmed' }
    @{ Name = 'Groups failure with HRESULT'; Status = 0; Lines = $success + @('DC policy groups parsing failed: 0x80070057'); Expected = 'Unconfirmed' }
    @{ Name = 'Rules failure with private suffix'; Status = 0; Mode = '-Rules'; Lines = $rulesSuccess + @('DC policy rules parsing failed (0x80070057) C:\private\PolicyRules.xml'); Expected = 'Unconfirmed' }
    @{ Name = 'error-prefixed parser failure'; Status = 0; Lines = $success + @('ERROR: DC policy groups parsing failed.'); Expected = 'Unconfirmed' }
    @{ Name = 'parser error with private suffix'; Status = 0; Mode = '-Rules'; Lines = $rulesSuccess + @('DC policy rules parsing error: C:\private\PolicyRules.xml'); Expected = 'Unconfirmed' }
    @{ Name = 'failure prefix needs a delimiter'; Status = 0; Lines = $success + @('DC policy groups parsing failedness'); Expected = 'Passed' }
    @{ Name = 'partial success'; Status = 0; Lines = @($success[0]); Expected = 'Unconfirmed' }
)
foreach ($case in $cases) {
    $mode = $case.Mode ?? '-Groups'
    $result = Get-HostedXmlResult -Status $case.Status -Mode $mode -Output $case.Lines
    if ($result.Outcome -ne $case.Expected) {
        throw "$($case.Name) expected $($case.Expected), got $($result.Outcome)."
    }
    if ($result.Diagnostics -match 'C:\\private|parsing failed:|Invalid command line argument:|is not supported') {
        throw "$($case.Name) leaked raw native output."
    }
    if ($case.Lines -match '0x80070057' -and 'Diagnostic code 0x80070057' -notin $result.Diagnostics) {
        throw "$($case.Name) lost a sanitized diagnostic code."
    }
    Write-Host "PASS $($case.Name)"
}
