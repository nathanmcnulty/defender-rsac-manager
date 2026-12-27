# Exercise candidate selection without loading UI Automation or launching the app.
$ErrorActionPreference = 'Stop'
$tokens = $null
$errors = $null
$driver = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'native_picker.ps1'), [ref]$tokens, [ref]$errors
)
if ($errors) { throw ($errors -join [Environment]::NewLine) }
$selector = $driver.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Select-FilenameEdit'
}, $true)
. ([scriptblock]::Create($selector.Extent.Text))

function New-Candidate([string]$Id, [string]$Signal, [bool]$Writable = $true) {
    [pscustomobject]@{
        RuntimeId = $Id
        StandardId = $Signal -eq 'id'
        StandardHost = $Signal -eq 'host'
        FilenameLabel = $Signal -eq 'label'
        Writable = $Writable
    }
}

function Assert-Selection([object[]]$Candidates, [string]$ExpectedId, [string]$Case) {
    $actual = Select-FilenameEdit $Candidates
    if ([string]$actual.RuntimeId -cne $ExpectedId) { throw "Filename selection fixture failed: $Case" }
}

$id = New-Candidate '1' 'id'
$hostMatch = New-Candidate '2' 'host'
$label = New-Candidate '3' 'label'
$unrelated = New-Candidate '4' 'none'
$readonly = New-Candidate '5' 'id' $false
Assert-Selection @() '' 'empty'
Assert-Selection @($id, $unrelated) '1' 'standard ID'
Assert-Selection @($hostMatch, $unrelated) '2' 'standard host'
Assert-Selection @($label, $unrelated) '3' 'filename label'
Assert-Selection @($readonly, $unrelated) '' 'no writable match'
Assert-Selection @($readonly, $label) '3' 'read-only edit excluded'
Assert-Selection @($id, (New-Candidate '1' 'host')) '1' 'duplicate runtime ID'
Assert-Selection @($id, $hostMatch) '' 'conflicting targets'
Write-Output 'Filename selector fixtures passed'
