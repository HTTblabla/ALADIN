param(
    [ValidateSet("2022", "2023", "2024", "2025")]
    [string]$Year = "2025",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$projectRoot = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $projectRoot "ALADIN.csproj"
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

if (-not $dotnetPath) {
    throw "dotnet SDK was not found. Install .NET 8 SDK x64 first, then run this script again."
}

$sdks = & $dotnetPath --list-sdks 2>$null
if (-not $sdks) {
    throw "dotnet is installed, but no SDK was found. Install .NET 8 SDK x64 first."
}

if (-not ($sdks | Select-String '^8\.')) {
    throw ".NET 8 SDK was not found. Install .NET 8 SDK x64 first."
}

$revitFolder = "C:\Program Files\Autodesk\Revit $Year"
if (-not (Test-Path $revitFolder)) {
    throw "Revit $Year is not installed at expected path: $revitFolder"
}

& $dotnetPath build $projectFile -c $Configuration -p:RevitYear=$Year
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "Build completed for Revit $Year."
