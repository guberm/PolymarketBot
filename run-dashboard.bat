@echo off
rem Native .NET Core dashboard (WinForms) — replaces the Electron UI.
set "EXE=%~dp0dotnet\PolymarketDashboardWin\bin\Release\net8.0-windows\PolymarketDashboard.exe"
if exist "%EXE%" (
    start "" "%EXE%"
) else (
    echo Dashboard not built - run: dotnet build dotnet\PolymarketDashboardWin -c Release
    pause
)
