@echo off
setlocal EnableExtensions DisableDelayedExpansion
"%~dp0streamio-setup.exe" nssm
exit /b %ERRORLEVEL%
