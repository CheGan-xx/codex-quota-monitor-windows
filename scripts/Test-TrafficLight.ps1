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
if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) {
    throw "Executable not found: $Executable"
}

$statePaths = @(
    (Join-Path ([System.IO.Path]::GetTempPath()) 'CodexQuotaMonitor\activity-state.json'),
    (Join-Path $env:LOCALAPPDATA 'CodexQuotaMonitor\activity-state.json')
)

function Wait-LatestSnapshot {
    param([string]$ExpectedState)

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
                # The running widget may promote and remove the temporary state
                # while this test reads it. Retry both supported locations.
            }
        }

        $latest = $snapshots |
            Sort-Object { [DateTimeOffset]$_.updatedAt } -Descending |
            Select-Object -First 1
        if ($null -ne $latest -and
            $latest.state -eq $ExpectedState -and
            $latest.message -eq 'regression-test') {
            return $latest
        }

        Start-Sleep -Milliseconds 50
    } while ([DateTimeOffset]::Now -lt $deadline)

    throw "Expected traffic-light state was not observed: $ExpectedState."
}
$cases = @(
    @{ Command = 'waiting'; Expected = 'Waiting'; Light = 'red' },
    @{ Command = 'working'; Expected = 'Working'; Light = 'yellow' },
    @{ Command = 'done'; Expected = 'Done'; Light = 'green' },
    @{ Command = 'idle'; Expected = 'Idle'; Light = 'dark' }
)

$results = foreach ($case in $cases) {
    $process = Start-Process -FilePath $Executable `
        -ArgumentList @('status', $case.Command, 'regression-test') `
        -WindowStyle Hidden `
        -PassThru `
        -Wait

    $snapshot = Wait-LatestSnapshot -ExpectedState $case.Expected
    [pscustomobject]@{
        Light = $case.Light
        Expected = $case.Expected
        Actual = $snapshot.state
        ExitCode = $process.ExitCode
        Passed = $process.ExitCode -eq 0 -and $snapshot.state -eq $case.Expected
    }
}

$results | Format-Table -AutoSize
if ($results.Passed -contains $false) {
    throw 'Traffic-light regression failed.'
}

Write-Host 'Traffic-light regression passed (4/4).'
