<#
.SYNOPSIS
  Launches Chrome with remote debugging enabled so the BrowserConsoleMcp server
  can read its console and DOM.

.PARAMETER Port
  The remote-debugging port. Default 9222 (the server's default).

.PARAMETER Url
  Optional URL to open, e.g. http://localhost:5555.

.NOTES
  Uses a dedicated user-data-dir so it won't disturb your normal Chrome profile.
  Chrome refuses to enable remote debugging on an already-running default profile,
  which is why a separate profile is used here.
#>
param(
    [int]$Port = 9222,
    [string]$Url = "http://localhost:5555"
)

$chrome = @(
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
    "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe",
    "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $chrome) { throw "Chrome not found." }

$profileDir = Join-Path $env:LOCALAPPDATA "BrowserConsoleMcp\chrome-debug-profile"
New-Item -ItemType Directory -Force -Path $profileDir | Out-Null

& $chrome `
    "--remote-debugging-port=$Port" `
    "--user-data-dir=$profileDir" `
    "--no-first-run" `
    "--no-default-browser-check" `
    $Url

Write-Host "Chrome launched with remote debugging on port $Port (profile: $profileDir)."
