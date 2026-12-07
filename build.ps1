# Compila o Controle Termico G15 e gera o instalador.
#   .\build.ps1            -> dist\G15Fan.exe + dist\ControleTermicoG15-Setup-<versao>.exe
#   .\build.ps1 -SemSetup  -> apenas dist\G15Fan.exe
# Requisitos: Windows 10/11 (o compilador C# ja vem no Windows). Para o instalador: Inno Setup 6.
param([switch]$SemSetup)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Force dist | Out-Null

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /codepage:65001 /target:winexe /optimize+ /out:dist\G15Fan.exe `
    /win32manifest:src\app.manifest /win32icon:assets\logo.ico `
    /resource:assets\logo.png,G15Fan.logo.png /resource:assets\logo.ico,G15Fan.logo.ico `
    /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll src\G15Fan.cs
if ($LASTEXITCODE -ne 0) { throw "Falha na compilacao" }
Write-Host "OK: dist\G15Fan.exe"

if ($SemSetup) { return }
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
          "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
          "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { Write-Warning "Inno Setup 6 nao encontrado: instalador nao gerado (winget install JRSoftware.InnoSetup)"; return }
& $iscc /Q installer\G15Fan.iss
if ($LASTEXITCODE -ne 0) { throw "Falha ao gerar o instalador" }
Get-ChildItem dist\*Setup*.exe | ForEach-Object { Write-Host "OK: dist\$($_.Name)" }
