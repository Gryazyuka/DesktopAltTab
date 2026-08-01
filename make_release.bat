@echo off
setlocal EnableExtensions
cd /d "%~dp0"
call build.bat
if errorlevel 1 exit /b 1

set "PUB=%~dp0bin\Release\net8.0-windows\win-x64\publish"
set "OUT=%~dp0release_output"
set "PKG=%OUT%\DesktopAltTab_2.1.0_Windows_x64"

rmdir /S /Q "%OUT%" 2>nul
mkdir "%PKG%"

copy /Y "%PUB%\DesktopAltTab.exe" "%PKG%\" >nul
copy /Y README_UA.txt "%PKG%\" >nul
copy /Y README_EN.txt "%PKG%\" >nul
copy /Y QUICK_START_UA.txt "%PKG%\" >nul
copy /Y CHANGELOG.txt "%PKG%\" >nul

powershell -NoProfile -Command "Compress-Archive -Path '%PKG%\*' -DestinationPath '%OUT%\DesktopAltTab_2.1.0_Windows_x64.zip' -Force"
powershell -NoProfile -Command "$h=(Get-FileHash '%PUB%\DesktopAltTab.exe' -Algorithm SHA256).Hash; Set-Content '%OUT%\DesktopAltTab_2.1.0_SHA256.txt' ('DesktopAltTab.exe  SHA-256: '+$h)"

echo.
echo Universal release archive created:
echo %OUT%\DesktopAltTab_2.1.0_Windows_x64.zip
echo.
start "" "%OUT%"
pause
