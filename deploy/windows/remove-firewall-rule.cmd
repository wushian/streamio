@echo off
setlocal EnableExtensions DisableDelayedExpansion
call "%~dp0service-config.cmd" || exit /b 1
"%~dp0streamio-setup.exe" unfirewall %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" if not "%STREAMIO_NO_PAUSE%"=="1" pause
exit /b %RC%
