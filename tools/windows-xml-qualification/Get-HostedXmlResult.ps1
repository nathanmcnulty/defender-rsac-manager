function Get-HostedXmlResult([int] $Status, [string] $Mode, [object[]] $Output) {
    $kind = $Mode.TrimStart('-')
    $markers = @(
        "DC policy $kind parsing succeeded"
        "$kind verified with success"
    )
    $lines = @($Output | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_ })
    $parseFailure = '^(?:error:\s*)?DC policy (?:groups|rules) parsing (?:failed|error)(?=$|[\s:.!(])'
    $switch = '-?(?:DeviceControl|TestPolicyXml|Groups|Rules)'
    $cliRejection = '^(?:error:\s*)?(?:' +
        "(?:invalid command line argument|unknown command|unsupported command)(?:\s*:\s*$switch)?|" +
        '(?:-?DeviceControl|-?TestPolicyXml) (?:command )?is not supported)[.!]?$'
    $rejected = @($lines -match $cliRejection)
    $other = @($lines | Where-Object { $_ -notmatch $cliRejection -and $_ -notmatch '^0x[0-9a-f]{8}$' })

    $validGroupGraph = $kind -ne 'Groups' -or
        ('Has Group Dependency Loop: no' -in $lines -and 'Has Group Dependency Loop: yes' -notin $lines)
    $outcome = 'Unconfirmed'
    if ($Status -eq 0 -and $markers[0] -in $lines -and $markers[1] -in $lines -and
        $validGroupGraph -and !$rejected.Count -and !($lines -match $parseFailure)) {
        $outcome = 'Passed'
    } elseif ($Status -ne 0 -and $rejected.Count -and !$other.Count) {
        # Skip only when the transcript gives a clear CLI rejection without competing evidence.
        $outcome = 'CliRejected'
    }

    # Retain known diagnostics and HRESULTs only. Native output can contain machine-local data.
    $safe = @($lines | Where-Object {
        $_ -in $markers -or $_ -match '^Has Group Dependency Loop: (yes|no)$' -or
        $_ -match '^DC policy (groups|rules) parsing failed[.!]?$'
    })
    foreach ($code in [regex]::Matches(($lines -join "`n"), '(?i)\b0x[0-9a-f]{8}\b').Value | Select-Object -Unique) {
        $safe += "Diagnostic code $code"
    }
    if ($rejected.Count) { $safe += 'CLI reported an invalid or unsupported command.' }
    if ($safe.Count -eq 0) { $safe = @('No recognized native diagnostic. Other output withheld.') }

    [pscustomobject]@{ Outcome = $outcome; Diagnostics = $safe }
}
