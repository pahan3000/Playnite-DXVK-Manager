@echo off
rem Builds DXVK Manager and packs dist\DXVK_Manager_<version>.pext (needs MSBuild or the .NET SDK).
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0pack.ps1" -NoPause
if errorlevel 1 (echo. & echo BUILD FAILED - send me the error above. & pause & exit /b 1)
echo.
echo Done. Drag the .pext from the dist\ folder onto the Playnite window, then restart Playnite.
if exist "%~dp0dist" (
  dir /b "%~dp0dist\*.pext" 2>nul
  explorer "%~dp0dist"
)
pause
