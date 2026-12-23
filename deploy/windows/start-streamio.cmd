@echo off
setlocal EnableExtensions DisableDelayedExpansion
call "%~dp0service-config.cmd" || exit /b 1
rem Unattended callers set STREAMIO_NO_PAUSE=1 and must already be elevated.
set "OP=up"
if not "%STREAMIO_NO_PAUSE%"=="1" "%SystemRoot%\System32\fltmc.exe" >nul 2>&1 || set "OP=elevate"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "%~dp0streamio-service.ps1" %OP% %*
set "RC=%ERRORLEVEL%"
if "%STREAMIO_NO_PAUSE%"=="1" exit /b %RC%
rem The elevated window shows its own result.
if "%OP%"=="elevate" exit /b %RC%
if not "%RC%"=="0" (
    pause
    exit /b %RC%
)
setlocal EnableDelayedExpansion
set "CMD_LINE=!CMDCMDLINE!"
if /i not "!CMD_LINE:/c =!"=="!CMD_LINE!" pause
endlocal
exit /b %RC%
