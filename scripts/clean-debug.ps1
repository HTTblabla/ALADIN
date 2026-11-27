<#
.SYNOPSIS
    Don dep _debug: chi giu 1 thu muc cho moi phien ban Revit (2022..2025),
    xoa toan bo thu muc hotfix (2025-hotfix, 2025-hotfix2..22, *-microtool).

.EXAMPLE
    .\clean-debug.ps1 -WhatIf     # chi liet ke, khong xoa
    .\clean-debug.ps1             # xoa that (hoi xac nhan tung thu muc: them -Confirm:$false de bo qua)
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param()

$ErrorActionPreference = 'Stop'
$repoRoot  = Split-Path -Parent $PSScriptRoot
$debugRoot = Join-Path $repoRoot '_debug'
if (-not (Test-Path $debugRoot)) { $debugRoot = Join-Path $PSScriptRoot '_debug' }
if (-not (Test-Path $debugRoot)) { throw "Khong thay thu muc _debug" }

Get-ChildItem $debugRoot -Directory |
    Where-Object { $_.Name -match '^\d{4}-hotfix' } |
    Sort-Object Name |
    ForEach-Object {
        if ($PSCmdlet.ShouldProcess($_.FullName, 'Remove-Item -Recurse -Force')) {
            Remove-Item $_.FullName -Recurse -Force
            Write-Host "Da xoa $($_.Name)"
        }
    }

Write-Host "`nCon lai trong _debug:" -ForegroundColor Cyan
Get-ChildItem $debugRoot -Directory | ForEach-Object { Write-Host "  $($_.Name)" }
