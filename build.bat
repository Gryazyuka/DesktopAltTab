@echo off
setlocal
cd /d "%~dp0"
echo Building DesktopAltTab 2.1.0 Final...
echo.
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if errorlevel 1 (
  echo.
  echo Build failed.
  pause
  exit /b 1
)
echo.
echo Build complete. Opening publish folder...
start "" "%~dp0bin\Release\net8.0-windows\win-x64\publish"
pause
