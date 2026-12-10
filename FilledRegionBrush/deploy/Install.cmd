@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Brush.ps1"
set "result=%ERRORLEVEL%"
if not "%result%"=="0" echo Installation failed. See the message above.
pause
exit /b %result%
