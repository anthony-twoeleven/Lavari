@echo off
setlocal
cd /d "%~dp0"
dotnet run --project src\Lavari.AppHost\Lavari.AppHost.csproj
exit /b %ERRORLEVEL%
