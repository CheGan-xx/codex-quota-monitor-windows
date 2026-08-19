@echo off
setlocal
set "APP_PATH=%~dp0CodexQuotaMonitor.exe"
if not exist "%APP_PATH%" set "APP_PATH=%~dp0publish\CodexQuotaMonitor.exe"
if not exist "%APP_PATH%" (
  echo CodexQuotaMonitor.exe not found. Please extract the complete release package.
  pause
  exit /b 1
)
start "CodexQuotaMonitor" "%APP_PATH%"
