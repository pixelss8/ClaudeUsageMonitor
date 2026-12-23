# Builds ClaudeUsageMeter.exe with the C# compiler that ships with Windows (.NET Framework 4.x). No installs needed.
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }

$running = Get-Process ClaudeUsageMeter -ErrorAction SilentlyContinue
if ($running) { Write-Host 'Closing the running meter so it can be rebuilt...'; $running | Stop-Process -Force; Start-Sleep -Milliseconds 500 }

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    "/out:$PSScriptRoot\ClaudeUsageMeter.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
    "$PSScriptRoot\ClaudeUsageMeter.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Write-Host "Built $PSScriptRoot\ClaudeUsageMeter.exe"
