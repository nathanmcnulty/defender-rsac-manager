# Exercise candidate selection without loading UI Automation or launching the app.
$ErrorActionPreference = 'Stop'
$tokens = $null
$errors = $null
$driver = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'native_picker.ps1'), [ref]$tokens, [ref]$errors
)
if ($errors) { throw ($errors -join [Environment]::NewLine) }
$selectors = $driver.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -in @('Select-FilenameEdit', 'Test-SyntheticSavePrefill')
}, $true)
foreach ($selector in $selectors) {
    . ([scriptblock]::Create($selector.Extent.Text))
}

function New-Candidate([string]$Id, [string]$Signal, [bool]$Writable = $true) {
    [pscustomobject]@{
        RuntimeId = $Id
        StandardId = $Signal -eq 'id'
        StandardHost = $Signal -eq 'host'
        FilenameLabel = $Signal -eq 'label'
        NativeEditChain = $Signal -eq 'native'
        SyntheticSavePrefill = $Signal -eq 'prefill'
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
$prefill = New-Candidate '6' 'prefill'
$nativeChain = New-Candidate '7' 'native'
Assert-Selection @($prefill, $unrelated) '6' 'synthetic Save prefill'
Assert-Selection @($nativeChain, $unrelated) '7' 'standard native edit chain'
Assert-Selection @($prefill, $nativeChain) '' 'conflicting additional signals'
Assert-Selection @((New-Candidate '8' 'prefill' $false), $unrelated) '' 'read-only synthetic match'
$duplicate = Select-FilenameEdit @($prefill, (New-Candidate '6' 'native'))
if (-not $duplicate.SyntheticSavePrefill) { throw 'Synthetic match flag lost on deduplication' }

foreach ($suggestion in @('Offline sample.dcproject', 'Offline sample')) {
    if (-not (Test-SyntheticSavePrefill 'Save' $suggestion)) { throw 'Synthetic suggestion missed' }
    if (Test-SyntheticSavePrefill 'Open' $suggestion) { throw 'Prefill matcher must be Save-only' }
}
foreach ($otherValue in @('', 'Offline sample.dcproject.bak', 'offline sample', ' Offline sample', '.\Offline sample.dcproject')) {
    if (Test-SyntheticSavePrefill 'Save' $otherValue) { throw 'Inexact suggestion matched' }
}
Write-Output 'Filename selector fixtures passed'
