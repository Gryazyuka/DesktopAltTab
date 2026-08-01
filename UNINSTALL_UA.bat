@echo off
setlocal
set "DST=%LocalAppData%\Programs\DesktopAltTab"
echo Перед видаленням закрийте DesktopAltTab через меню трея

echo та вимкніть «Запускати разом із Windows».
pause
rmdir /S /Q "%DST%" 2>nul
echo Основну папку програми видалено.
echo Налаштування залишено у %LocalAppData%\DesktopAltTab
echo Їх можна видалити вручну, якщо вони більше не потрібні.
pause
