@echo off
setlocal EnableExtensions DisableDelayedExpansion
call "%~dp0service-config.cmd" || exit /b 1
"%~dp0streamio-setup.exe" console %*
set "RC=%ERRORLEVEL%"
if "%RUN_CONSOLE_NO_PAUSE%"=="1" exit /b %RC%
setlocal EnableDelayedExpansion
set "CMD_LINE=!CMDCMDLINE!"
if /i not "!CMD_LINE:/c =!"=="!CMD_LINE!" pause
endlocal
exit /b %RC%
