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

    function Find-Control($Root, $Type, [string[]]$Names, [string]$Id) {
        $condition = [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty, $Type),
            [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ProcessIdProperty, $AppId)
        )
        $controls = $Root.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)
        foreach ($control in $controls) {
            $state = $control.Current
            if ($state.ProcessId -eq $AppId -and $state.IsEnabled -and -not $state.IsOffscreen -and
                (!$Names -or $state.Name -cin $Names) -and (!$Id -or $state.AutomationId -ceq $Id)) {
                return $control
            }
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
        $filename = Wait-For {
            $combo = Find-Control $dialog ([Windows.Automation.ControlType]::ComboBox) -Id '1148'
            if ($combo) { Find-Control $combo ([Windows.Automation.ControlType]::Edit) }
        }
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb filename ValuePattern"
        $value = Get-Pattern $filename ([Windows.Automation.ValuePattern]::Pattern)
        if ($value.Current.IsReadOnly) { throw 'Filename edit is read-only' }
        Write-Output "$script:stage`: passed"

        $script:stage = "native $Verb filename entry"
        if (-not [PickerWindows]::IsOwnedBy($dialogHandle, $mainHandle, $AppId)) { throw 'Ownership changed' }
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
