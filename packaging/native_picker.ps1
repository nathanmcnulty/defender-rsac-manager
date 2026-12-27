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

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, ScanCode;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    public static IntPtr GetDialogFocus(IntPtr dialog, IntPtr owner, int process)
    {
        uint pid;
        uint thread = GetWindowThreadProcessId(dialog, out pid);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
        return thread != 0 && pid == process && IsOwnedBy(dialog, owner, process) &&
            GetForegroundWindow() == dialog &&
            GetGUIThreadInfo(thread, ref info) && info.Active == dialog &&
            (info.Flags & 0x1E) == 0 && info.Capture == IntPtr.Zero &&
            BelongsTo(info.Focus, process) && IsChild(dialog, info.Focus)
            ? info.Focus : IntPtr.Zero;
    }

    public static bool HasDialogFocus(IntPtr dialog, IntPtr owner, int process)
    {
        return GetDialogFocus(dialog, owner, process) != IntPtr.Zero;
    }

    private static Input KeyInput(ushort key, bool release)
    {
        return new Input {
            Type = 1,
            Data = new InputData { Keyboard = new KeyboardInput {
                Key = key, Flags = release ? 2u : 0u
            }}
        };
    }

    public static bool SendFilenameMnemonic(IntPtr dialog, IntPtr owner, int process)
    {
        const ushort Alt = 0x12, N = 0x4E;
        foreach (int key in new int[] { 0x10, 0x11, Alt, 0x5B, 0x5C, N })
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
                return false;

        var keys = new[] { KeyInput(Alt, false), KeyInput(N, false),
                           KeyInput(N, true), KeyInput(Alt, true) };
        return HasDialogFocus(dialog, owner, process) && GetForegroundWindow() == dialog &&
            SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(Input))) == keys.Length;
    }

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

    function Get-VisibleControls($Root, $Type) {
        $condition = [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty, $Type),
            [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ProcessIdProperty, $AppId)
        )
        $controls = $Root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
        foreach ($control in $controls) {
            $state = $control.Current
            if ($state.ProcessId -eq $AppId -and $state.IsEnabled -and -not $state.IsOffscreen) {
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
                $candidate.FilenameLabel -or $candidate.NativeEditChain -or $candidate.SyntheticSavePrefill)) {
                if (-not $matchesById.ContainsKey($candidate.RuntimeId) -or $candidate.SyntheticSavePrefill) {
                    $matchesById[$candidate.RuntimeId] = $candidate
                }
            }
        }
        if ($matchesById.Count -gt 1) { throw 'Ambiguous filename edit identity' }
        if ($matchesById.Count -eq 1) { return $matchesById.Values | Select-Object -First 1 }
    }

    function Find-EligibleFocusedEdit($Candidates, [string]$FocusedId) {
        if (-not $FocusedId) { return }
        foreach ($candidate in $Candidates) {
            if ($candidate.Writable -and $candidate.RuntimeId -ceq $FocusedId) { return $candidate }
        }
    }

    function Select-MnemonicFilenameEdit($Candidates, [string]$BeforeId, [string]$FocusedId) {
        if (-not $BeforeId -or $BeforeId -ceq $FocusedId) { return }
        Find-EligibleFocusedEdit $Candidates $FocusedId
    }

    function Get-FilenameCandidates($Dialog, [IntPtr]$DialogHandle, [string]$Verb) {
        if (-not [PickerWindows]::IsOwnedBy($DialogHandle, $mainHandle, $AppId)) { throw 'Ownership changed' }
        $walker = [Windows.Automation.TreeWalker]::RawViewWalker
        $dialogId = $Dialog.GetRuntimeId() -join ','
        if (-not $dialogId) { throw 'Dialog identity unavailable' }
        $edits = @(
            Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::Edit)
            Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::Document) |
                Where-Object { $_.Current.ClassName -ceq 'Edit' }
        )
        $candidates = @(
            foreach ($edit in $edits) {
                $state = $edit.Current
                $comboParent = $false
                $nativeEditChain = $false
                $standardHost = $false
                $insideDialog = $false
                $parent = $walker.GetParent($edit)
                for ($depth = 0; $parent -and $depth -lt 32; $depth++) {
                    $parentState = $parent.Current
                    if ($parentState.ProcessId -ne $AppId) { break }
                    if (($parent.GetRuntimeId() -join ',') -ceq $dialogId) {
                        $insideDialog = $true
                        break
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
                $runtimeId = $edit.GetRuntimeId() -join ','
                if (-not $runtimeId) { continue }
                $label = $state.LabeledBy
                $knownLabels = @('File name:', 'File name')
                $filenameLabel = $state.Name -cin $knownLabels
                if ($label -and $label.Current.ProcessId -eq $AppId) {
                    $filenameLabel = $filenameLabel -or $label.Current.Name -cin $knownLabels
                }
                $value = $null
                $writable = $edit.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$value) -and
                    -not $value.Current.IsReadOnly
                $syntheticSavePrefill = $false
                if ($writable -and $Verb -ceq 'Save') {
                    # Compare the pinned app's synthetic suggestion in memory. Retain only the match bit.
                    $syntheticSavePrefill = Test-SyntheticSavePrefill $Verb $value.Current.Value
                }
                [pscustomobject]@{
                    RuntimeId = $runtimeId
                    StandardId = $state.AutomationId -ceq '1001'
                    StandardHost = $standardHost
                    FilenameLabel = $filenameLabel
                    NativeEditChain = $nativeEditChain
                    SyntheticSavePrefill = $syntheticSavePrefill
                    Writable = $writable
                    Element = $edit
                }
            }
        )
        $script:filenameCounts = 'edits={0} id1001={1} host={2} label={3} writable={4} nativeEditChain={5} syntheticSavePrefill={6}' -f
            $candidates.Count,
            @($candidates | Where-Object StandardId).Count,
            @($candidates | Where-Object StandardHost).Count,
            @($candidates | Where-Object FilenameLabel).Count,
            @($candidates | Where-Object Writable).Count,
            @($candidates | Where-Object NativeEditChain).Count,
            @($candidates | Where-Object SyntheticSavePrefill).Count
        $candidates
    }

    function Get-DialogFocusedId([IntPtr]$DialogHandle) {
        if (-not [PickerWindows]::HasDialogFocus($DialogHandle, $mainHandle, $AppId)) {
            throw 'Expected owned dialog does not have foreground focus'
        }
        $focused = [Windows.Automation.AutomationElement]::FocusedElement
        if ($focused -and $focused.Current.ProcessId -eq $AppId -and
            $focused.Current.HasKeyboardFocus -and
            [PickerWindows]::HasDialogFocus($DialogHandle, $mainHandle, $AppId)) {
            return ($focused.GetRuntimeId() -join ',')
        }
    }

    function Use-FilenameMnemonic($Dialog, [IntPtr]$DialogHandle, $Candidates, [string]$Verb) {
        # Microsoft documents Alt+N as File name focus in Open and Save As.
        # The chord is attempted once, only in the foreground owned dialog.
        $script:stage = "native $Verb filename focus baseline ID"
        $beforeId = Get-DialogFocusedId $DialogHandle
        if (-not $beforeId) { throw 'Cannot read a guarded baseline focus ID' }
        Write-Host "$script:stage`: passed"

        if (Find-EligibleFocusedEdit $Candidates $beforeId) {
            # Move off an initially focused edit without invoking a dialog action.
            $script:stage = "native $Verb filename focus Cancel SetFocus"
            $cancelButtons = @(
                Get-VisibleControls $Dialog ([Windows.Automation.ControlType]::Button) |
                    Where-Object {
                        $_.Current.AutomationId -ceq '2' -and $_.Current.Name -cin @('Cancel', '&Cancel')
                    }
            )
            if ($cancelButtons.Count -ne 1) { throw 'Unique dialog Cancel button unavailable' }
            $cancel = $cancelButtons[0]
            $cancelId = $cancel.GetRuntimeId() -join ','
            if (-not $cancelId -or $cancelId -ceq $beforeId -or
                $cancel.Current.ProcessId -ne $AppId -or
                (Get-DialogFocusedId $DialogHandle) -cne $beforeId) {
                throw 'Cannot establish a safe focus baseline'
            }
            $cancel.SetFocus()
            Write-Host "$script:stage`: passed"

            $script:stage = "native $Verb filename focus Cancel ID verification"
            $focusUntil = [Math]::Min(70, $deadline.Elapsed.TotalSeconds + 2)
            do {
                $beforeId = Get-DialogFocusedId $DialogHandle
                if ($beforeId -ceq $cancelId) { break }
                Start-Sleep -Milliseconds 100
            } while ($deadline.Elapsed.TotalSeconds -lt $focusUntil)
            if ($beforeId -cne $cancelId) { throw 'Dialog Cancel button did not receive focus' }
            Write-Host "$script:stage`: passed"
        } else {
            Write-Host "native $Verb filename focus Cancel reset: skipped"
        }

        $script:stage = "native $Verb filename focus SendInput"
        $beforeNative = [PickerWindows]::GetDialogFocus($DialogHandle, $mainHandle, $AppId)
        if ($beforeNative -eq [IntPtr]::Zero -or (Get-DialogFocusedId $DialogHandle) -cne $beforeId -or
            -not [PickerWindows]::SendFilenameMnemonic($DialogHandle, $mainHandle, $AppId)) {
            throw 'Filename focus mnemonic unavailable'
        }
        Write-Host "$script:stage`: passed"

        $script:stage = "native $Verb filename focus post-chord outcome"
        $nativeChanged = $false
        $uiaChanged = $false
        $withinWritable = $false
        $until = [Math]::Min(70, $deadline.Elapsed.TotalSeconds + 2)
        try {
            do {
                $nativeFocus = [PickerWindows]::GetDialogFocus($DialogHandle, $mainHandle, $AppId)
                $nativeChanged = $nativeChanged -or ($nativeFocus -ne [IntPtr]::Zero -and $nativeFocus -ne $beforeNative)
                $focusedId = Get-DialogFocusedId $DialogHandle
                $uiaChanged = $uiaChanged -or ($focusedId -and $focusedId -cne $beforeId)
                $withinWritable = $withinWritable -or [bool](Find-EligibleFocusedEdit $Candidates $focusedId)
                $match = Select-MnemonicFilenameEdit $Candidates $beforeId $focusedId
                if ($match) {
                    $current = @(Get-FilenameCandidates $Dialog $DialogHandle $Verb)
                    $confirmedId = Get-DialogFocusedId $DialogHandle
                    if ($confirmedId -ceq $focusedId) {
                        $confirmed = Select-MnemonicFilenameEdit $current $beforeId $confirmedId
                        if ($confirmed) { return $confirmed }
                    }
                }
                Start-Sleep -Milliseconds 100
            } while ($deadline.Elapsed.TotalSeconds -lt $until)
            throw 'Filename focus did not move to an eligible edit'
        } finally {
            Write-Host "native $Verb filename focus observations: nativeChanged=$nativeChanged uiaChanged=$uiaChanged withinWritable=$withinWritable"
        }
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
            $candidates = @(Wait-For {
                Get-FilenameCandidates $dialog $dialogHandle $Verb | Where-Object Writable
            })
            $filenameMatch = Select-FilenameEdit $candidates
        } catch {
            if ($script:filenameCounts) {
                Write-Output "$script:stage structural counts: $script:filenameCounts"
            }
            throw
        }
        Write-Output "$script:stage`: passed"

        $usedMnemonic = -not $filenameMatch
        if ($usedMnemonic) {
            $filenameMatch = Use-FilenameMnemonic $dialog $dialogHandle $candidates $Verb
            Write-Output "$script:stage`: passed"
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
        if ($usedMnemonic -and (Get-DialogFocusedId $dialogHandle) -cne $filenameMatch.RuntimeId) {
            throw 'Verified filename edit lost focus'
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
