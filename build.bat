@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo === Publish single-file RealLauncher.exe (like original) ===
dotnet publish -c Release -r win-x64 --self-contained false -p:DebugType=none -p:DebugSymbols=false
if errorlevel 1 (
  echo.
  echo BUILD FAILED
  pause
  exit /b 1
)
echo.
echo OK: bin\Release\net10.0-windows\win-x64\publish\RealLauncher.exe
pause
