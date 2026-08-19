param(
    [string]$Executable
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Executable)) {
    $candidates = @(
        (Join-Path $PSScriptRoot '..\CodexQuotaMonitor.exe'),
        (Join-Path $PSScriptRoot '..\publish\CodexQuotaMonitor.exe')
    )
    $Executable = $candidates |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($Executable)) {
    throw 'CodexQuotaMonitor.exe was not found. Pass its path with -Executable.'
}

$Executable = [IO.Path]::GetFullPath($Executable)
$statePaths = @(
    (Join-Path ([System.IO.Path]::GetTempPath()) 'CodexQuotaMonitor\activity-state.json'),
    (Join-Path $env:LOCALAPPDATA 'CodexQuotaMonitor\activity-state.json')
)

function Wait-LatestSnapshot {
    param([string]$ExpectedState, [string]$ExpectedMessage)

    $deadline = [DateTimeOffset]::Now.AddSeconds(3)
    do {
        $snapshots = foreach ($path in $statePaths) {
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
                continue
            }

            try {
                Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
            }
            catch {
                # The desktop process can atomically promote the fallback between
                # Test-Path and Get-Content. Retry both locations until timeout.
            }
        }

        $latest = $snapshots |
            Sort-Object { [DateTimeOffset]$_.updatedAt } -Descending |
            Select-Object -First 1
        if ($null -ne $latest -and
            $latest.state -eq $ExpectedState -and
            $latest.message -eq $ExpectedMessage) {
            return $latest
        }

        Start-Sleep -Milliseconds 50
    } while ([DateTimeOffset]::Now -lt $deadline)

    throw "Expected state was not observed: $ExpectedState / $ExpectedMessage."
}
$cases = @(
    @{ Event = 'SessionStart'; Command = 'idle'; Expected = 'Idle' },
    @{ Event = 'UserPromptSubmit'; Command = 'working'; Expected = 'Working' },
    @{ Event = 'PreToolUse'; Command = 'working'; Expected = 'Working' },
    @{ Event = 'PostToolUse'; Command = 'working'; Expected = 'Working' },
    @{ Event = 'PermissionRequest'; Command = 'waiting'; Expected = 'Waiting' },
    @{ Event = 'SubagentStart'; Command = 'working'; Expected = 'Working' },
    @{ Event = 'SubagentStop'; Command = 'working'; Expected = 'Working' },
    @{ Event = 'Stop'; Command = 'done'; Expected = 'Done' },
    @{ Event = 'SessionEnd'; Command = 'idle'; Expected = 'Idle' }
)

$results = foreach ($case in $cases) {
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $Executable `
        -ArgumentList @('status', $case.Command, $case.Event) `
        -WindowStyle Hidden `
        -PassThru `
        -Wait
    $stopwatch.Stop()
    $snapshot = Wait-LatestSnapshot -ExpectedState $case.Expected -ExpectedMessage $case.Event
    [pscustomobject]@{
        Event = $case.Event
        Expected = $case.Expected
        Actual = $snapshot.state
        ExitCode = $process.ExitCode
        Milliseconds = $stopwatch.ElapsedMilliseconds
        Passed = $process.ExitCode -eq 0 -and $snapshot.state -eq $case.Expected -and $snapshot.message -eq $case.Event
    }
}

$results | Format-Table -AutoSize
if ($results.Passed -contains $false) {
    throw 'Hook handler mapping regression failed.'
}
Write-Host "Hook handler mapping regression passed ($($results.Count)/$($results.Count))."
