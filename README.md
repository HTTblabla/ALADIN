# ALADIN for Visual Studio

Personal Revit add-in scaffold for `ALADIN`, supporting:

- Revit 2022
- Revit 2023
- Revit 2024
- Revit 2025

## Version strategy

- Revit 2022-2024 build against `net48`
- Revit 2025 build against `net8.0-windows`

This split is required because Autodesk moved Revit 2025 to `.NET 8`.

## Folder structure

- `Addin/`: shared C# source code
- `Assets/`: ribbon icons and future static resources
- `scripts/`: helper PowerShell scripts

## Prerequisites

Install these on Windows before building:

1. `.NET 8 SDK x64`
2. Visual Studio 2022
3. workload `Desktop development with .NET`

Revit 2022-2025 are referenced directly from:

- `C:\Program Files\Autodesk\Revit 2022`
- `C:\Program Files\Autodesk\Revit 2023`
- `C:\Program Files\Autodesk\Revit 2024`
- `C:\Program Files\Autodesk\Revit 2025`

## Visual Studio setup

Open one of these solutions in Visual Studio:

- `D:\HTT\TIN_ADDIN\ALADIN.sln`
- `D:\HTT\TIN_ADDIN\ALADIN.2022.sln`
- `D:\HTT\TIN_ADDIN\ALADIN.2025.sln`

Recommended for now:

- open `ALADIN.2025.sln` if you only want to build Revit 2025 first
- open `ALADIN.2022.sln` if you only want to build Revit 2022 first

Use the configuration dropdown in the top toolbar to choose the Revit target:

- `Debug2022`
- `Debug2023`
- `Debug2024`
- `Debug2025`
- `Release2022`
- `Release2023`
- `Release2024`
- `Release2025`

If you open `ALADIN.2025.sln`, Visual Studio only shows normal `Debug` and `Release`, but both are mapped internally to Revit 2025.
The platform for Revit 2025 should be `x64`.
If you open `ALADIN.2022.sln`, Visual Studio only shows normal `Debug` and `Release`, but both are mapped internally to Revit 2022.
The platform for Revit 2022 should also be `x64`.

Then build normally:

1. `Build`
2. `Build Solution`

or press `Ctrl + Shift + B`.

Recommended Visual Studio install:

1. Visual Studio 2022
2. workload `Desktop development with .NET`
3. .NET 8 SDK x64

After a successful build, the project writes a user-level add-in manifest to:

- `%AppData%\Autodesk\Revit\Addins\<year>\ALADIN.addin`

For `ALADIN.2025.sln`:

- `Debug` builds to `D:\HTT\TIN_ADDIN\_debug\2025\`
- `Release` builds to `D:\HTT\TIN_ADDIN\_debug\2025-release\`

For `ALADIN.2022.sln`:

- `Debug` builds to `D:\HTT\TIN_ADDIN\_debug\2022\`
- `Release` builds to `D:\HTT\TIN_ADDIN\_debug\2022-release\`

Revit will then load the DLL directly from that debug folder through the generated `.addin` manifest.

Important:

- Revit usually cannot replace and reload an already loaded add-in assembly in the same session
- this debug folder setup makes testing cleaner, but if the DLL is already loaded, you still normally need to restart Revit to pick up a rebuilt DLL

## Debugging

Use Visual Studio to attach to the Revit process after Revit is running:

1. `Debug`
2. `Attach to Process...`
3. Choose `Revit.exe`

For the first test, launch Revit, open any model, then click:

- `ALADIN` tab
- `Tools` panel
- `Wall Centerline`

## Current sample tool

The starter currently includes one real command:

- `Wall Centerline`: select walls in the active 2D view and create detail lines on the wall centerline

Notes:

- best used in floor plan, section, elevation, or drafting views
- the command reads the wall `Location Line` and offsets back to the true wall centerline
- curtain or unusual wall cases may be skipped if Revit does not allow the curve to be created in the active view

## Replacing the icon

Ribbon icons are loaded from the output `Assets` folder:

- `Assets/icon16.png`
- `Assets/icon32.png`

To replace the icon later, keep the same file names and overwrite those PNG files with your own artwork.

## Notes

- The source code is shared across all supported Revit versions.
- If you start using APIs that differ by version, gate them with conditional compilation such as `REVIT2022`, `REVIT2023`, `REVIT2024`, `REVIT2025`.
- The default add-in GUID is a starter value. Change it before shipping your real add-in.
