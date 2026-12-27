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
        $node.Name -in @('Select-FilenameEdit', 'Test-FilenameLabel', 'Test-ContainedBounds', 'Get-VerticalOverlap', 'Test-FilenameRow', 'Get-LogicalFilenameCandidates', 'Test-SyntheticSavePrefill')
}, $true)
foreach ($selector in $selectors) {
    . ([scriptblock]::Create($selector.Extent.Text))
}

function New-Candidate([string]$Id, [string]$Signal, [bool]$Writable = $true) {
    [pscustomobject]@{
        RuntimeId = $Id
        IsCombo = $false
        ComboId = $null
        Contained = $true
        StandardId = $Signal -eq 'id'
        StandardHost = $Signal -eq 'host'
        FilenameLabel = $Signal -eq 'label'
        NativeEditChain = $Signal -eq 'native'
        SyntheticSavePrefill = $Signal -eq 'prefill'
        FilenameRow = $Signal -eq 'row'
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
function Assert-Ambiguous([object[]]$Candidates) {
    try {
        $null = Select-FilenameEdit $Candidates
    } catch {
        if ($_.Exception.Message -eq 'Ambiguous filename edit identity') { return }
        throw
    }
    throw 'Ambiguous metadata must block the mnemonic fallback'
}
Assert-Ambiguous @($id, $hostMatch)
$prefill = New-Candidate '6' 'prefill'
$nativeChain = New-Candidate '7' 'native'
Assert-Selection @($prefill, $unrelated) '6' 'synthetic Save prefill'
Assert-Selection @($nativeChain, $unrelated) '7' 'standard native edit chain'
Assert-Ambiguous @($prefill, $nativeChain)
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
$row = New-Candidate '9' 'row'
Assert-Selection @($row, $unrelated) '9' 'unique writable edit on filename row'
Assert-Selection @((New-Candidate '9' 'row' $false), $unrelated) '' 'read-only row edit'
Assert-Ambiguous @($row, (New-Candidate '10' 'row'))
Assert-Ambiguous @($row, $id)

foreach ($label in @('File name:', 'File name', '&File name:', 'File &name:')) {
    if (-not (Test-FilenameLabel $label)) { throw 'Exact normalized filename label missed' }
}
foreach ($otherLabel in @('', 'File names:', 'File type:', 'Your File name:')) {
    if (Test-FilenameLabel $otherLabel) { throw 'Unrelated filename label matched' }
}

function New-Rect($Left, $Top, $Width, $Height) {
    [pscustomobject]@{
        Left = $Left; Right = $Left + $Width
        Top = $Top; Bottom = $Top + $Height
        Width = $Width; Height = $Height
    }
}

$dialog = New-Rect 100 100 500 400
$label = New-Rect 120 400 50 16
if (-not (Test-FilenameRow $dialog $label (New-Rect 175 396 280 24))) {
    throw 'Writable edit geometry on the filename row missed'
}
foreach ($otherRect in @(
    (New-Rect 175 421 280 24)
    (New-Rect 110 396 40 24)
    (New-Rect 155 396 280 24)
    (New-Rect 175 396 430 24)
    (New-Rect 175 396 0 24)
    (New-Rect 175 414 280 24)
)) {
    if (Test-FilenameRow $dialog $label $otherRect) { throw 'Unsafe filename row geometry matched' }
}
if (-not (Test-FilenameRow $dialog $label (New-Rect 175 389 280 22))) {
    throw 'Majority overlap with offset centers should match'
}
if (Test-FilenameRow $dialog $label (New-Rect 175 390 280 18)) {
    throw 'Exactly half overlap must fail'
}

$combo = New-Candidate 'combo' 'row'
$combo.IsCombo = $true
$edit = New-Candidate 'edit' 'row'
$edit.ComboId = $combo.RuntimeId
Assert-Selection @(Get-LogicalFilenameCandidates @($combo)) 'combo' 'direct filename row ComboBox'
Assert-Selection @(Get-LogicalFilenameCandidates @($combo, $edit)) 'edit' 'linked writable edit preferred'
$combo.FilenameRow = $false
$edit.Writable = $false
Assert-Selection @(Get-LogicalFilenameCandidates @($combo, $edit)) 'combo' 'linked ComboBox with positive child row evidence'
$combo.FilenameRow = $false
Assert-Selection @(Get-LogicalFilenameCandidates @($combo)) '' 'no fallback without row evidence'
$combo.Contained = $false
Assert-Selection @(Get-LogicalFilenameCandidates @($combo, $edit)) '' 'noncontained ComboBox rejected'
$combo.Contained = $true
$anotherEdit = New-Candidate 'second-edit' 'row'
$anotherEdit.ComboId = $combo.RuntimeId
$ambiguous = $false
try {
    $null = Get-LogicalFilenameCandidates @($combo, $edit, $anotherEdit)
} catch {
    if ($_.Exception.Message -ne 'Ambiguous filename row edits for ComboBox') { throw }
    $ambiguous = $true
}
if (-not $ambiguous) { throw 'Ambiguous ComboBox descendants accepted' }

Write-Output 'Filename selector fixtures passed'
