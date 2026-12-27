param(
    [Parameter(Mandatory)][int]$AppId,
    [Parameter(Mandatory)][string]$ProjectPath,
    [Parameter(Mandatory)][string]$SavedCopy
)

$ErrorActionPreference = 'Stop'
$stage = 'interactive Windows session'
try {
    $app = [Diagnostics.Process]::GetProcessById($AppId)
    if (-not [Environment]::UserInteractive -or $app.SessionId -eq 0 -or
        $app.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId) {
        throw 'Interactive session required'
    }
    Write-Output "$stage`: passed"

    $stage = 'UI Automation initialization'
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
    Add-Type -ReferencedAssemblies @(
        [Windows.Automation.AutomationElement].Assembly.Location
        [Windows.Automation.ControlType].Assembly.Location
        [System.Windows.Point].Assembly.Location
    ) -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

public static class PickerWindows
{
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    private const uint GW_OWNER = 4;
    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr parameter);

    public static bool IsOwnedBy(IntPtr window, IntPtr owner, int process)
    {
        return window != owner && BelongsTo(window, process) &&
            BelongsTo(owner, process) && GetWindow(window, GW_OWNER) == owner;
    }

    public static IntPtr[] FindOwnedWindows(uint thread, IntPtr owner, int process)
    {
        var windows = new List<IntPtr>();
        EnumThreadWindows(thread, (window, parameter) =>
        {
            if (IsOwnedBy(window, owner, process))
                windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows.ToArray();
    }

    public static bool BelongsTo(IntPtr window, int process)
    {
        uint owner;
        return GetWindowThreadProcessId(window, out owner) != 0 && owner == process;
    }

    public static Task InvokeAsync(InvokePattern pattern)
    {
        return Task.Run(() => pattern.Invoke());
    }
}
'@

    $deadline = [Diagnostics.Stopwatch]::StartNew()

    function Wait-For([scriptblock]$Probe) {
        $until = [Math]::Min(70, $deadline.Elapsed.TotalSeconds + 15)
        do {
            if ($app.HasExited) { throw 'Application exited' }
            try {
                $result = & $Probe
                if ($null -ne $result) { return $result }
            } catch [Windows.Automation.ElementNotAvailableException] {
                # A control can disappear while the view changes.
            }
            Start-Sleep -Milliseconds 150
        } while ($deadline.Elapsed.TotalSeconds -lt $until)
        throw 'Check timed out'
    }

    function Get-OwnedElement([IntPtr]$Handle) {
        if ([PickerWindows]::BelongsTo($Handle, $AppId)) {
            $element = [Windows.Automation.AutomationElement]::FromHandle($Handle)
            if ($element.Current.ProcessId -eq $AppId) { return $element }
        }
    }

    function Get-VisibleControls($Root, $Type, [switch]$IncludeDisabled) {
        $condition = [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty, $Type),
            [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ProcessIdProperty, $AppId)
        )
        $controls = $Root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
        foreach ($control in $controls) {
            $state = $control.Current
            if ($state.ProcessId -eq $AppId -and ($IncludeDisabled -or $state.IsEnabled) -and -not $state.IsOffscreen) {
                $control
            }
        }
    }

    function Find-Control($Root, $Type, [string[]]$Names, [string]$Id) {
        foreach ($control in (Get-VisibleControls $Root $Type)) {
            $state = $control.Current
            if ((!$Names -or $state.Name -cin $Names) -and (!$Id -or $state.AutomationId -ceq $Id)) {
                return $control
            }
        }
    }

    function Test-SyntheticSavePrefill([string]$Verb, [string]$Value) {
        return $Verb -ceq 'Save' -and $Value -cin @('Offline sample.dcproject', 'Offline sample')
    }

    function Select-FilenameEdit($Candidates) {
        $matchesById = @{}
        foreach ($candidate in $Candidates) {
            if ($candidate.Writable -and ($candidate.StandardId -or $candidate.StandardHost -or
                $candidate.FilenameLabel -or $candidate.NativeEditChain -or $candidate.SyntheticSavePrefill -or
                $candidate.FilenameRow)) {
                if (-not $matchesById.ContainsKey($candidate.RuntimeId) -or $candidate.SyntheticSavePrefill) {
                    $matchesById[$candidate.RuntimeId] = $candidate
                }
            }
        }
        if ($matchesById.Count -gt 1) { throw 'Ambiguous filename edit identity' }
        if ($matchesById.Count -eq 1) { return $matchesById.Values | Select-Object -First 1 }
    }

    function Test-FilenameLabel([string]$Name) {
        return ($Name.Replace('&', '').Trim().TrimEnd(':').Trim()) -ceq 'File name'
    }

    function Test-ContainedBounds($Outer, $Inner) {
        return $Outer.Width -gt 0 -and $Outer.Height -gt 0 -and
            $Inner.Width -gt 0 -and $Inner.Height -gt 0 -and
            $Inner.Left -ge $Outer.Left -and $Inner.Right -le $Outer.Right -and
            $Inner.Top -ge $Outer.Top -and $Inner.Bottom -le $Outer.Bottom
    }

    function Get-VerticalOverlap($First, $Second) {
        return [Math]::Max(0, [Math]::Min($First.Bottom, $Second.Bottom) - [Math]::Max($First.Top, $Second.Top))
    }

    function Test-FilenameRow($DialogBounds, $LabelBounds, $ControlBounds) {
        if (-not (Test-ContainedBounds $DialogBounds $LabelBounds) -or
            -not (Test-ContainedBounds $DialogBounds $ControlBounds)) { return $false }
        $shorterHeight = [Math]::Min($LabelBounds.Height, $ControlBounds.Height)
        return $ControlBounds.Left -ge $LabelBounds.Right -and
            (Get-VerticalOverlap $LabelBounds $ControlBounds) -gt $shorterHeight / 2
    }

    function Get-LogicalFilenameCandidates($Candidates) {
        foreach ($candidate in $Candidates) {
            if (-not $candidate.IsCombo) {
                $candidate
                continue
            }
            if (-not $candidate.Writable -or -not $candidate.Contained) { continue }
            $rowEdits = @($Candidates | Where-Object {
                -not $_.IsCombo -and $_.FilenameRow -and $_.ComboId -ceq $candidate.RuntimeId
            } | Sort-Object RuntimeId -Unique)
            if ($rowEdits.Count -gt 1) { throw 'Ambiguous filename row edits for ComboBox' }
            if ($rowEdits.Count -eq 1) {
                # The edit and its nearest ComboBox are two representations of the same field.
                if ($rowEdits[0].Writable) { continue }
                $candidate.FilenameRow = $true
            }
            if ($candidate.FilenameRow) { $candidate }
        }
    }

    function Get-FilenameCandidates($Dialog, [IntPtr]$DialogHandle, [string]$Verb) {
        if (-not [PickerWindows]::IsOwnedBy($DialogHandle, $mainHandle, $AppId)) { throw 'Ownership changed' }
        $walker = [Windows.Automation.TreeWalker]::RawViewWalker
        $dialogId = $Dialog.GetRuntimeId() -join ','
        if (-not $dialogId) { throw 'Dialog identity unavailable' }
        $dialogBounds = $Dialog.Current.BoundingRectangle
        $labelsById = @{}
        $labelsWithoutId = 0
        foreach ($label in (Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::Text) -IncludeDisabled)) {
            $labelState = $label.Current
            if (Test-FilenameLabel $labelState.Name) {
                $labelId = $label.GetRuntimeId() -join ','
                if ($labelId) {
                    $labelsById[$labelId] = $labelState.BoundingRectangle
                } else {
                    $labelsWithoutId++
                }
            }
        }
        $labelBounds = $null
        if ($labelsById.Count -eq 1 -and $labelsWithoutId -eq 0) { $labelBounds = $labelsById.Values | Select-Object -First 1 }

        $controls = @(
            Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::Edit)
            Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::Document) |
                Where-Object { $_.Current.ClassName -ceq 'Edit' }
            Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::ComboBox)
        )
        $candidates = @(
            foreach ($control in $controls) {
                $state = $control.Current
                $isCombo = $state.ControlType -eq [Windows.Automation.ControlType]::ComboBox
                $comboId = $null
                $comboParent = $false
                $nativeEditChain = $false
                $standardHost = $false
                $insideDialog = $false
                $parent = $walker.GetParent($control)
                for ($depth = 0; $parent -and $depth -lt 32; $depth++) {
                    $parentState = $parent.Current
                    if ($parentState.ProcessId -ne $AppId) { break }
                    if (($parent.GetRuntimeId() -join ',') -ceq $dialogId) {
                        $insideDialog = $true
                        break
                    }
                    if (-not $isCombo -and $null -eq $comboId -and
                        $parentState.ControlType -eq [Windows.Automation.ControlType]::ComboBox) {
                        $comboId = $parent.GetRuntimeId() -join ','
                    }
                    if ($parentState.AutomationId -cin @('FileNameControlHost', '1148')) {
                        $standardHost = $true
                    }
                    if ($depth -eq 0) { $comboParent = $parentState.ClassName -ceq 'ComboBox' }
                    if ($depth -eq 1 -and $comboParent -and $parentState.ClassName -ceq 'ComboBoxEx32' -and
                        $state.ClassName -ceq 'Edit') {
                        $nativeEditChain = $true
                    }
                    $parent = $walker.GetParent($parent)
                }
                if (-not $insideDialog) { continue }
                $runtimeId = $control.GetRuntimeId() -join ','
                if (-not $runtimeId) { continue }
                $label = $state.LabeledBy
                $filenameLabel = -not $isCombo -and (Test-FilenameLabel $state.Name)
                if (-not $isCombo -and $label -and $label.Current.ProcessId -eq $AppId -and
                    -not $label.Current.IsOffscreen) {
                    $filenameLabel = $filenameLabel -or (Test-FilenameLabel $label.Current.Name)
                }
                $value = $null
                $writable = $control.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$value) -and
                    -not $value.Current.IsReadOnly
                $syntheticSavePrefill = $false
                if (-not $isCombo -and $writable -and $Verb -ceq 'Save') {
                    # Compare the pinned app's synthetic suggestion in memory. Retain only the match bit.
                    $syntheticSavePrefill = Test-SyntheticSavePrefill $Verb $value.Current.Value
                }
                [pscustomobject]@{
                    RuntimeId = $runtimeId
                    IsCombo = $isCombo
                    ComboId = $comboId
                    Contained = Test-ContainedBounds $dialogBounds $state.BoundingRectangle
                    VerticalOverlap = $null -ne $labelBounds -and
                        (Get-VerticalOverlap $labelBounds $state.BoundingRectangle) -gt 0
                    StandardId = -not $isCombo -and $state.AutomationId -ceq '1001'
                    StandardHost = -not $isCombo -and $standardHost
                    FilenameLabel = $filenameLabel
                    NativeEditChain = -not $isCombo -and $nativeEditChain
                    SyntheticSavePrefill = $syntheticSavePrefill
                    FilenameRow = $null -ne $labelBounds -and
                        (Test-FilenameRow $dialogBounds $labelBounds $state.BoundingRectangle)
                    Writable = $writable
                    Element = $control
                }
            }
        )
        $edits = @($candidates | Where-Object { -not $_.IsCombo })
        $rowEdits = @($edits | Where-Object FilenameRow)
        $rowCombos = @($candidates | Where-Object { $_.IsCombo -and $_.FilenameRow })
        $script:filenameCounts = 'edits={0} id1001={1} host={2} label={3} writable={4} nativeEditChain={5} syntheticSavePrefill={6} filenameStaticLabels={7} rowEdits={8} writableRowEdits={9} overlapControls={10} rowComboBoxes={11} writableRowComboBoxes={12}' -f
            $edits.Count,
            @($edits | Where-Object StandardId).Count,
            @($edits | Where-Object StandardHost).Count,
            @($edits | Where-Object FilenameLabel).Count,
            @($edits | Where-Object Writable).Count,
            @($edits | Where-Object NativeEditChain).Count,
            @($edits | Where-Object SyntheticSavePrefill).Count,
            ($labelsById.Count + $labelsWithoutId),
            $rowEdits.Count,
            @($rowEdits | Where-Object Writable).Count,
            @($candidates | Where-Object VerticalOverlap).Count,
            $rowCombos.Count,
            @($rowCombos | Where-Object Writable).Count
        Get-LogicalFilenameCandidates $candidates
    }

    function Get-Pattern($Control, $Pattern) {
        if ($app.HasExited -or $Control.Current.ProcessId -ne $AppId) { throw 'Ownership changed' }
        $value = $null
        if (-not $Control.TryGetCurrentPattern($Pattern, [ref]$value)) { throw 'Pattern unavailable' }
        return $value
    }

    function Start-Button($Button) {
        [PickerWindows]::InvokeAsync((Get-Pattern $Button ([Windows.Automation.InvokePattern]::Pattern)))
    }

    function Complete-Button($Invocation) {
        if (-not $Invocation.Wait(3000)) { throw 'Button invocation timed out' }
    }

    function Use-Picker([string]$Title, [string]$Verb, $Launcher) {
        $script:stage = "native $Verb owned dialog"
        $dialog = Wait-For {
            if ($Launcher.IsFaulted -or $Launcher.IsCanceled) {
                $script:stage = "native $Verb launcher invocation"
                throw 'Launcher invocation failed'
            }
            $app.Refresh()
            $dialogs = @(
                foreach ($thread in $app.Threads) {
                    foreach ($handle in [PickerWindows]::FindOwnedWindows($thread.Id, $mainHandle, $AppId)) {
                        if (-not [PickerWindows]::IsOwnedBy($handle, $mainHandle, $AppId)) { continue }
                        $element = Get-OwnedElement $handle
                        if ($element -and $element.Current.ClassName -ceq '#32770' -and
                            $element.Current.Name -ceq $Title -and -not $element.Current.IsOffscreen) {
                            $element
                        }
                    }
                }
            )
            if ($dialogs.Count -gt 1) { throw 'Ambiguous owned dialog' }
            if ($dialogs.Count -eq 1) { return $dialogs[0] }
        }
        $dialogHandle = [IntPtr]$dialog.Current.NativeWindowHandle
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb filename edit discovery"
        $script:filenameCounts = $null
        try {
            $filenameMatch = Wait-For {
                Select-FilenameEdit @(Get-FilenameCandidates $dialog $dialogHandle $Verb)
            }
        } catch {
            if ($script:filenameCounts) {
                Write-Output "$script:stage structural counts: $script:filenameCounts"
            }
            throw
        }
        Write-Output "$script:stage`: passed"

        if ($filenameMatch.FilenameRow) {
            Write-Output "native $Verb filename label adjacency: passed"
        }

        if ($filenameMatch.SyntheticSavePrefill) {
            Write-Output 'native Save synthetic filename prefill matcher: passed'
        }

        $script:stage = "native $Verb filename ValuePattern"
        $value = Get-Pattern $filenameMatch.Element ([Windows.Automation.ValuePattern]::Pattern)
        if ($value.Current.IsReadOnly) { throw 'Filename edit is read-only' }
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb filename entry"
        if (-not [PickerWindows]::IsOwnedBy($dialogHandle, $mainHandle, $AppId)) { throw 'Ownership changed' }
        $currentMatch = Select-FilenameEdit @(Get-FilenameCandidates $dialog $dialogHandle $Verb)
        if (-not $currentMatch -or $currentMatch.RuntimeId -cne $filenameMatch.RuntimeId -or
            -not [PickerWindows]::IsOwnedBy($dialogHandle, $mainHandle, $AppId)) {
            throw 'Verified filename target changed'
        }
        $value.SetValue($ProjectPath)
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb accept button discovery"
        $accept = Wait-For {
            Find-Control $dialog ([Windows.Automation.ControlType]::Button) -Names @($Verb, "&$Verb") -Id '1'
        }
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb accept button InvokePattern"
        $pattern = Get-Pattern $accept ([Windows.Automation.InvokePattern]::Pattern)
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb accept button invocation"
        if (-not [PickerWindows]::IsOwnedBy($dialogHandle, $mainHandle, $AppId)) { throw 'Ownership changed' }
        Complete-Button ([PickerWindows]::InvokeAsync($pattern))
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb launcher invocation"
        Complete-Button $Launcher
        Write-Output "$script:stage`: passed"
    }

    $stage = 'owned packaged app window'
    $main = Wait-For {
        $app.Refresh()
        Get-OwnedElement $app.MainWindowHandle
    }
    $mainHandle = [IntPtr]$main.Current.NativeWindowHandle
    Write-Output "$stage`: passed"

    $stage = 'offline sample control discovery'
    $sample = Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Button) -Names 'Try the offline sample'
    }
    Write-Output "$stage`: passed"

    $stage = 'offline sample control InvokePattern'
    $pattern = Get-Pattern $sample ([Windows.Automation.InvokePattern]::Pattern)
    Write-Output "$stage`: passed"

    $stage = 'native Save launcher invocation'
    $invocation = [PickerWindows]::InvokeAsync($pattern)
    Use-Picker 'Save the offline sample' 'Save' $invocation

    $stage = 'synthetic project file creation'
    Wait-For {
        if (Test-Path -LiteralPath $ProjectPath -PathType Leaf) { return $true }
    } | Out-Null
    Copy-Item -LiteralPath $ProjectPath -Destination $SavedCopy
    Write-Output "$stage`: passed"

    $stage = 'close project to welcome'
    $close = Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Button) -Names @('_Close project', 'Close project')
    }
    Complete-Button (Start-Button $close)
    Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Button) -Names 'Try the offline sample'
    } | Out-Null
    Write-Output "$stage`: passed"

    $stage = 'native Open picker and reopened status'
    $open = Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Button) -Names @('_Open project', 'Open project')
    }
    $invocation = Start-Button $open
    Use-Picker 'Open local project' 'Open' $invocation
    $stage = 'reopened project status'
    $status = "Opened $([IO.Path]::GetFileName($ProjectPath)) $([char]0x00B7) Project format 2"
    Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Text) -Names $status
    } | Out-Null
    Write-Output "$stage`: passed"
} catch {
    Write-Output "$stage`: failed"
    exit 1
}
