<#
.SYNOPSIS
    Copy ban build moi nhat tu  _debug\<nam>\  vao  installer\payload\<nam>\
    (chi lay cac file can thiet de chay, bo qua System.Windows.Forms.dll / .xml).

.DESCRIPTION
    Dung sau khi build ra o D va test OK, de "dong goi" DLL vao bo cai dat.
    Sau do chay Install.ps1 (hoac Install.bat) de cai vao phan user o C.

.PARAMETER Years
    Nam can dong goi, vd:  -Years 2024,2025 . Mac dinh: tat ca 2022..2025.

.EXAMPLE
    .\Stage.ps1
.EXAMPLE
    .\Stage.ps1 -Years 2025
#>
[CmdletBinding()]
param(
    [string[]]$Years = @('2022','2023','2024','2025')
)

$ErrorActionPreference = 'Stop'
$AddinName = 'ALADIN'

$ScriptDir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot    = Split-Path -Parent $ScriptDir
$DebugRoot   = Join-Path $RepoRoot '_debug'
$PayloadRoot = Join-Path $ScriptDir 'payload'

# Cac file can copy (net8 can deps.json + runtimeconfig.json; pdb de debug)
$include = @(
    "$AddinName.dll",
    "$AddinName.deps.json",
    "$AddinName.runtimeconfig.json",
    "$AddinName.pdb"
)

foreach ($year in $Years) {
    $src = Join-Path $DebugRoot $year
    if (-not (Test-Path (Join-Path $src "$AddinName.dll"))) {
        Write-Warning "[$year] Chua build (khong thay $src\$AddinName.dll). Bo qua."
        continue
    }

    $dst = Join-Path $PayloadRoot $year
    if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dst | Out-Null

    foreach ($f in $include) {
        $p = Join-Path $src $f
        if (Test-Path $p) { Copy-Item $p $dst -Force }
    }
    Write-Host "[$year] Da dong goi -> $dst" -ForegroundColor Green
}

Write-Host ""
Write-Host "Xong. Tiep theo chay Install.ps1 (hoac double-click Install.bat)." -ForegroundColor Cyan
