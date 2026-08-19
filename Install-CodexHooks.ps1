param(
    [switch]$Uninstall,
    [string]$TargetCodexHome,
    [string]$MonitorExecutable
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($TargetCodexHome)) {
    $TargetCodexHome = Join-Path $env:USERPROFILE '.codex'
}

if ([string]::IsNullOrWhiteSpace($MonitorExecutable)) {
    $candidates = @(
        (Join-Path $PSScriptRoot 'CodexQuotaMonitor.exe'),
        (Join-Path $PSScriptRoot 'publish\CodexQuotaMonitor.exe')
    )
    $MonitorExecutable = $candidates |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
}

if (-not $Uninstall) {
    if ([string]::IsNullOrWhiteSpace($MonitorExecutable) -or
        -not (Test-Path -LiteralPath $MonitorExecutable -PathType Leaf)) {
        throw 'CodexQuotaMonitor.exe was not found. Keep this installer beside the release executable or pass -MonitorExecutable.'
    }
    $MonitorExecutable = [IO.Path]::GetFullPath($MonitorExecutable)
    $escapedMonitorExecutable = $MonitorExecutable.Replace("'", "''")
}

$hooksPath = Join-Path $TargetCodexHome 'hooks.json'

function Test-IsMonitorGroup {
    param($Group)
    foreach ($handler in @($Group.hooks)) {
        $commands = @(($handler.command -as [string]), ($handler.commandWindows -as [string]))
        if ($commands | Where-Object { $_ -like '*CodexQuotaMonitor.exe* status *' }) {
            return $true
        }
    }
    return $false
}

function Write-JsonAtomically {
    param([string]$Path, $Value)
    $temporaryPath = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    $replacementBackup = "$Path.$([Guid]::NewGuid().ToString('N')).replace-backup"
    $json = $Value | ConvertTo-Json -Depth 30
    $utf8WithoutBom = New-Object System.Text.UTF8Encoding($false)
    try {
        [IO.File]::WriteAllText($temporaryPath, $json, $utf8WithoutBom)
        if (Test-Path -LiteralPath $Path) {
            [IO.File]::Replace($temporaryPath, $Path, $replacementBackup)
        }
        else {
            [IO.File]::Move($temporaryPath, $Path)
        }
    }
    finally {
        if (Test-Path -LiteralPath $temporaryPath) {
            Remove-Item -LiteralPath $temporaryPath -Force
        }
        if (Test-Path -LiteralPath $replacementBackup) {
            Remove-Item -LiteralPath $replacementBackup -Force
        }
    }
}

New-Item -ItemType Directory -Path $TargetCodexHome -Force | Out-Null

if (Test-Path -LiteralPath $hooksPath) {
    $backupPath = "$hooksPath.backup-$([DateTime]::Now.ToString('yyyyMMdd-HHmmss'))"
    Copy-Item -LiteralPath $hooksPath -Destination $backupPath
    try {
        $configuration = Get-Content -LiteralPath $hooksPath -Raw | ConvertFrom-Json
    }
    catch {
        throw "Existing hooks.json is invalid. It was left unchanged: $hooksPath"
    }
}
else {
    $configuration = [pscustomobject]@{
        description = 'User lifecycle hooks'
        hooks = [pscustomobject]@{}
    }
}

if ($null -eq $configuration.hooks) {
    $configuration | Add-Member -MemberType NoteProperty -Name hooks -Value ([pscustomobject]@{}) -Force
}

$events = [ordered]@{
    SessionStart = @{ Command = 'idle'; Label = '空闲'; Matcher = '*' }
    UserPromptSubmit = @{ Command = 'working'; Label = '工作中'; Matcher = $null }
    PreToolUse = @{ Command = 'working'; Label = '工作中'; Matcher = '*' }
    PostToolUse = @{ Command = 'working'; Label = '工作中'; Matcher = '*' }
    PermissionRequest = @{ Command = 'waiting'; Label = '等待处理'; Matcher = '*' }
    SubagentStart = @{ Command = 'working'; Label = '工作中'; Matcher = '*' }
    SubagentStop = @{ Command = 'working'; Label = '工作中'; Matcher = '*' }
    Stop = @{ Command = 'done'; Label = '已完成'; Matcher = $null }
    SessionEnd = @{ Command = 'idle'; Label = '空闲'; Matcher = '*' }
}

foreach ($entry in $events.GetEnumerator()) {
    $eventName = $entry.Key
    $existingProperty = $configuration.hooks.PSObject.Properties[$eventName]
    $existingGroups = if ($null -eq $existingProperty) { @() } else { @($existingProperty.Value) }
    $updatedGroups = @($existingGroups | Where-Object { -not (Test-IsMonitorGroup $_) })

    if (-not $Uninstall) {
        # Codex uses the session's configured Windows shell. Explicitly invoking
        # Windows PowerShell makes this command reliable whether that outer shell
        # is PowerShell or cmd.exe, including install paths that contain spaces.
        $command = "powershell.exe -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -Command `"& '$escapedMonitorExecutable' status $($entry.Value.Command) $eventName`""
        $handler = [pscustomobject]@{
            type = 'command'
            command = $command
            commandWindows = $command
            timeout = if ($eventName -eq 'SessionEnd') { 3 } else { 5 }
            statusMessage = "Codex 状态：$($entry.Value.Label)"
        }
        $group = [ordered]@{}
        if ($null -ne $entry.Value.Matcher) {
            $group.matcher = $entry.Value.Matcher
        }
        $group.hooks = @($handler)
        $updatedGroups += [pscustomobject]$group
    }

    if ($updatedGroups.Count -gt 0) {
        $configuration.hooks | Add-Member -MemberType NoteProperty -Name $eventName -Value $updatedGroups -Force
    }
    else {
        $configuration.hooks.PSObject.Properties.Remove($eventName)
    }
}

Write-JsonAtomically -Path $hooksPath -Value $configuration

if ($Uninstall) {
    Write-Host "Codex Quota Monitor hooks removed from $hooksPath"
}
else {
    Write-Host "Codex Quota Monitor hooks installed in $hooksPath"
    Write-Host "Handler: $MonitorExecutable"
    Write-Host 'Restart Codex, run /hooks, review the commands, and trust them before testing a real task.'
}
