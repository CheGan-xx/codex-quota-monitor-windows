param(
    [string]$Installer = (Join-Path $PSScriptRoot '..\Install-CodexHooks.ps1'),
    [string]$Executable
)

$ErrorActionPreference = 'Stop'
$Installer = [IO.Path]::GetFullPath($Installer)

if ([string]::IsNullOrWhiteSpace($Executable)) {
    $Executable = @(
        (Join-Path $PSScriptRoot '..\CodexQuotaMonitor.exe'),
        (Join-Path $PSScriptRoot '..\publish\CodexQuotaMonitor.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($Executable)) {
    throw 'CodexQuotaMonitor.exe was not found. Pass its path with -Executable.'
}

$Executable = [IO.Path]::GetFullPath($Executable)
$testRoot = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'CodexQuotaMonitor.Tests'))
$testHome = [IO.Path]::GetFullPath((Join-Path $testRoot ([Guid]::NewGuid().ToString('N'))))
$hooksPath = Join-Path $testHome 'hooks.json'
$events = @(
    'SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse',
    'PermissionRequest', 'SubagentStart', 'SubagentStop', 'Stop', 'SessionEnd'
)

function Get-MonitorHandlers($configuration, [string]$eventName) {
    $property = $configuration.hooks.PSObject.Properties[$eventName]
    if ($null -eq $property) {
        return @()
    }

    return @($property.Value | ForEach-Object { @($_.hooks) } | Where-Object {
        ($_.command -as [string]) -like '*CodexQuotaMonitor.exe* status *'
    })
}

try {
    New-Item -ItemType Directory -Path $testHome -Force | Out-Null
    $fixture = [pscustomobject]@{
        description = 'installer regression fixture'
        hooks = [pscustomobject]@{
            SessionStart = @([pscustomobject]@{
                matcher = '*'
                hooks = @([pscustomobject]@{
                    type = 'command'
                    command = 'powershell.exe -NoProfile -Command "Write-Output unrelated"'
                    timeout = 5
                })
            })
        }
    }
    $fixture | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $hooksPath -Encoding utf8NoBOM

    & $Installer -TargetCodexHome $testHome -MonitorExecutable $Executable
    & $Installer -TargetCodexHome $testHome -MonitorExecutable $Executable

    $installed = Get-Content -LiteralPath $hooksPath -Raw | ConvertFrom-Json
    foreach ($eventName in $events) {
        $handlers = @(Get-MonitorHandlers $installed $eventName)
        if ($handlers.Count -ne 1) {
            throw "Expected one monitor handler for $eventName after repeated install; found $($handlers.Count)."
        }
        if ($handlers[0].command -notlike 'powershell.exe *' -or
            $handlers[0].commandWindows -ne $handlers[0].command) {
            throw "Unexpected Windows command shape for $eventName."
        }
    }

    $unrelatedBefore = @($installed.hooks.SessionStart | ForEach-Object { @($_.hooks) } |
        Where-Object { ($_.command -as [string]) -like '*Write-Output unrelated*' }).Count
    if ($unrelatedBefore -ne 1) {
        throw 'The unrelated SessionStart hook was not preserved during install.'
    }

    & $Installer -TargetCodexHome $testHome -MonitorExecutable $Executable -Uninstall
    $uninstalled = Get-Content -LiteralPath $hooksPath -Raw | ConvertFrom-Json
    foreach ($eventName in $events) {
        if (@(Get-MonitorHandlers $uninstalled $eventName).Count -ne 0) {
            throw "Monitor handler remained after uninstall: $eventName."
        }
    }

    $unrelatedAfter = @($uninstalled.hooks.SessionStart | ForEach-Object { @($_.hooks) } |
        Where-Object { ($_.command -as [string]) -like '*Write-Output unrelated*' }).Count
    if ($unrelatedAfter -ne 1) {
        throw 'The unrelated SessionStart hook was not preserved during uninstall.'
    }

    Write-Host 'Hook installer regression passed: idempotent install, scoped uninstall, unrelated hook preserved.'
}
finally {
    $resolvedHome = [IO.Path]::GetFullPath($testHome)
    $rootPrefix = $testRoot.TrimEnd('\') + '\'
    if ($resolvedHome.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $resolvedHome)) {
        Remove-Item -LiteralPath $resolvedHome -Recurse -Force
    }
}
