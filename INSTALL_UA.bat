@echo off
setlocal
set "SRC=%~dp0bin\Release\net8.0-windows\win-x64\publish"
set "DST=%LocalAppData%\Programs\DesktopAltTab"

if not exist "%SRC%\DesktopAltTab.exe" (
  echo Спочатку запустіть build.bat.
  pause
  exit /b 1
)

mkdir "%DST%" 2>nul
xcopy "%SRC%\*" "%DST%\" /E /I /Y >nul
start "" "%DST%\DesktopAltTab.exe"
echo.
echo DesktopAltTab встановлено до:
echo %DST%
echo.
echo Увімкніть автозапуск через меню значка у треї.
pause
