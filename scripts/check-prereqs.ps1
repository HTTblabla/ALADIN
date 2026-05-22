$years = "2022", "2023", "2024", "2025"
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot ".dotnet\dotnet.exe"
$dotnetPath = $null

if (Test-Path $localDotnet) {
    $dotnetPath = $localDotnet
}
else {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnet) {
        $dotnetPath = $dotnet.Source
    }
}

Write-Host "Prerequisite check"
Write-Host "=================="

if ($dotnetPath) {
    Write-Host "[OK] dotnet command found at $dotnetPath"
    $sdks = & $dotnetPath --list-sdks 2>$null
    if ($sdks) {
        Write-Host "[OK] Installed SDKs:"
        $sdks | ForEach-Object { Write-Host "     $_" }
    }
    else {
        Write-Host "[MISSING] dotnet SDK is not installed."
        Write-Host "          Install .NET 8 SDK x64 to build this workspace."
    }
}
else {
    Write-Host "[MISSING] .NET SDK is not installed."
    Write-Host "          Install .NET 8 SDK x64 to build this workspace."
}

foreach ($year in $years) {
    $revitFolder = "C:\Program Files\Autodesk\Revit $year"
    $apiPath = Join-Path $revitFolder "RevitAPI.dll"
    $apiUiPath = Join-Path $revitFolder "RevitAPIUI.dll"

    if ((Test-Path $apiPath) -and (Test-Path $apiUiPath)) {
        Write-Host "[OK] Revit $year API found."
    }
    else {
        Write-Host "[MISSING] Revit $year API not found at expected path."
    }
}
