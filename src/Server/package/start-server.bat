@echo off
rem CoopFoundry dedicated server. Settings: server.cfg. Stop: type "quit" then Enter (saves the island).
cd /d "%~dp0"
CoopFoundryServer.exe %*
echo.
echo Serveur arrete / server stopped (code %ERRORLEVEL%).
pause
