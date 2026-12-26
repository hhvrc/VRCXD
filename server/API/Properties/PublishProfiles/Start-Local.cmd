@echo off
cd /d "%~dp0"
echo Open the local URL printed below in your browser after the server starts.
echo Use the contents of the api-token file to connect. Press Ctrl+C to stop.
VRCX.API.exe --local
if errorlevel 1 pause
