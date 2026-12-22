# Builds reels.exe with the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'reels.exe'
if (Test-Path $exe) { & $exe stop; Start-Sleep -Milliseconds 300 }
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:exe /out:$exe /r:System.Web.Extensions.dll /r:System.Core.dll (Join-Path $PSScriptRoot 'reels.cs')
exit $LASTEXITCODE
