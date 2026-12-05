@echo off
setlocal
cd /d "%~dp0"
echo ========================================
echo  DxvkManager - build and pack .pext
echo  Folder: %CD%
echo ========================================
echo.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0pack.ps1" %*
set ERR=%ERRORLEVEL%
echo.
if not "%ERR%"=="0" (
  echo FAILED with code %ERR%
  if exist "%~dp0pack.log" type "%~dp0pack.log"
) else (
  if exist "%~dp0dist" dir /b "%~dp0dist\*.pext"
)
echo.
pause
exit /b %ERR%
