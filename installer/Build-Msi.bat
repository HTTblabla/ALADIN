@echo off
REM Double-click de dung MSI. Cua so se GIU LAI de doc ket qua/loi.
cd /d "%~dp0"
echo ============================================
echo   Dang dung ALADIN-Setup.msi ...
echo ============================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-Msi.ps1"
echo.
echo ============================================
echo   Xong. Kiem tra thu muc: output\ALADIN-Setup.msi
echo ============================================
pause
