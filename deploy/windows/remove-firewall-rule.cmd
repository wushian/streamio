@echo off
setlocal EnableExtensions DisableDelayedExpansion
call "%~dp0service-config.cmd" || exit /b 1
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "%~dp0streamio-service.ps1" unfirewall %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" if not "%STREAMIO_NO_PAUSE%"=="1" pause
exit /b %RC%
