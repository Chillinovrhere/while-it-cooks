# Removes the hooks and stops the background program. Delete this folder afterwards.
$exe = Join-Path $PSScriptRoot 'reels.exe'
if (-not (Test-Path $exe)) { Write-Host 'reels.exe is missing. Run install.ps1 first, then this.'; exit 1 }
& $exe uninstall
if ($LASTEXITCODE -ne 0) { Write-Host 'The hooks are still there, so keep this folder for now. Fix the problem above and run this again.'; exit 1 }
& $exe stop
Write-Host 'Done. You can delete this folder now.'
