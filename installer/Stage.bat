@echo off
REM Double-click de dong goi DLL tu _debug\<nam>\ vao payload\<nam>\.
REM Cua so se GIU LAI de doc ket qua/loi.
cd /d "%~dp0"
echo ============================================
echo   Dang dong goi DLL (Stage) ...
echo ============================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Stage.ps1" %*
echo.
echo ============================================
echo   Xong. Kiem tra thu muc: payload\
echo ============================================
pause
