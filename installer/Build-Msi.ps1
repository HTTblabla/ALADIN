<#
.SYNOPSIS
    Dong goi cac DLL trong payload thanh 1 file MSI (cai per-user, co UI chon nam).

.DESCRIPTION
    Tu dong phat hien nam nao co DLL trong installer\payload\<nam>\ va dua vao MSI.
    Ket qua:  installer\output\ALADIN-Setup.msi

    Yeu cau: WiX v5 (dotnet tool). Neu chua co:
        dotnet tool install --global wix --version 5.0.2
        dotnet tool install ... roi them UI ext (xem README).

.EXAMPLE
    .\Build-Msi.ps1
#>
[CmdletBinding()]
param(
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
$ScriptDir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$PayloadRoot = Join-Path $ScriptDir 'payload'
$WixDir      = Join-Path $ScriptDir 'wix'
$Wxs         = Join-Path $WixDir 'ALADIN.wxs'
$Addin       = Join-Path $WixDir 'ALADIN.addin'
$License     = Join-Path $WixDir 'license.rtf'

if (-not $OutDir) { $OutDir = Join-Path $ScriptDir 'output' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# ── Tim wix.dll (v5.x) ───────────────────────────────────────────────────────
$wixDll = Get-ChildItem "$env:USERPROFILE\.dotnet\tools\.store\wix" -Recurse -Filter wix.dll -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\5\.' } |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $wixDll) {
    throw "Khong tim thay WiX v5. Cai bang: dotnet tool install --global wix --version 5.0.2"
}

# ── Xac dinh nam co DLL ──────────────────────────────────────────────────────
$defs = @()
$haveAny = $false
foreach ($year in '2022','2023','2024','2025') {
    $dll = Join-Path $PayloadRoot "$year\ALADIN.dll"
    if (Test-Path $dll) {
        $defs += @('-d', "Have$year=1", '-d', "Payload$year=$(Join-Path $PayloadRoot $year)")
        $haveAny = $true
        Write-Host "[$year] co DLL  -> dua vao MSI" -ForegroundColor Green
    } else {
        $defs += @('-d', "Have$year=0")
        Write-Host "[$year] khong co -> bo qua" -ForegroundColor DarkGray
    }
}
if (-not $haveAny) { throw "payload rong. Hay chay Stage.ps1 truoc khi build MSI." }

$msi = Join-Path $OutDir 'ALADIN-Setup.msi'

$wixArgs = @(
    $wixDll, 'build', $Wxs,
    '-arch', 'x64',
    '-ext', 'WixToolset.UI.wixext',
    '-d', "AddinManifest=$Addin",
    '-d', "License=$License"
) + $defs + @('-o', $msi)

Write-Host ""
& dotnet @wixArgs
if ($LASTEXITCODE -ne 0) { throw "wix build that bai (exit $LASTEXITCODE)." }

Write-Host ""
Write-Host "Da tao MSI: $msi" -ForegroundColor Cyan
