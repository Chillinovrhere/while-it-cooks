# Builds reels.exe from reels.cs and adds its hooks to Claude Code. Run again after moving this folder.
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1')
if ($LASTEXITCODE -ne 0) { Write-Host 'Build failed, nothing was installed.'; exit 1 }
$config = Join-Path $PSScriptRoot 'config.json'
if (-not (Test-Path $config)) { Copy-Item (Join-Path $PSScriptRoot 'config.example.json') $config }
& (Join-Path $PSScriptRoot 'reels.exe') install
if ($LASTEXITCODE -ne 0) { exit 1 }
Write-Host 'Done. Send Claude something that takes a while. If nothing opens, restart Claude Code.'
