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
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

public static class PickerWindows
{
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    public static extern IntPtr GetLastActivePopup(IntPtr window);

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

    function Start-Button($Button) {
        if ($app.HasExited -or $Button.Current.ProcessId -ne $AppId) { throw 'Ownership changed' }
        [PickerWindows]::InvokeAsync($Button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern))
    }

    function Complete-Button($Invocation) {
        if (-not $Invocation.Wait(3000)) { throw 'Button invocation timed out' }
    }

    function Use-Picker([string]$Title, [string]$Verb) {
        $dialog = Wait-For {
            $popup = [PickerWindows]::GetLastActivePopup($mainHandle)
            if ($popup -eq $mainHandle -or
                [PickerWindows]::GetWindow($popup, 4) -ne $mainHandle) { return }
            $element = Get-OwnedElement $popup
            if ($element -and $element.Current.ClassName -ceq '#32770' -and
                $element.Current.Name -ceq $Title -and -not $element.Current.IsOffscreen) {
                return $element
            }
        }
        $filename = Wait-For {
            $combo = Find-Control $dialog ([Windows.Automation.ControlType]::ComboBox) -Id '1148'
            if ($combo) { Find-Control $combo ([Windows.Automation.ControlType]::Edit) }
        }
        $accept = Wait-For {
            Find-Control $dialog ([Windows.Automation.ControlType]::Button) -Names @($Verb, "&$Verb") -Id '1'
        }
        $filename.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($ProjectPath)
        Complete-Button (Start-Button $accept)
    }

    $stage = 'owned packaged app window'
    $main = Wait-For {
        $app.Refresh()
        Get-OwnedElement $app.MainWindowHandle
    }
    $mainHandle = [IntPtr]$main.Current.NativeWindowHandle
    Write-Output "$stage`: passed"

    $stage = 'native Save picker'
    $sample = Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Button) -Names 'Try the offline sample'
    }
    $invocation = Start-Button $sample
    Use-Picker 'Save the offline sample' 'Save'
    Complete-Button $invocation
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
    Use-Picker 'Open local project' 'Open'
    Complete-Button $invocation
    $status = "Opened $([IO.Path]::GetFileName($ProjectPath)) $([char]0x00B7) Project format 2"
    Wait-For {
        Find-Control $main ([Windows.Automation.ControlType]::Text) -Names $status
    } | Out-Null
    Write-Output "$stage`: passed"
} catch {
    Write-Output "$stage`: failed"
    exit 1
}
