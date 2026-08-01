DesktopAltTab 2.1.0 Final
=========================

DesktopAltTab is a lightweight, customizable replacement for the standard Windows Alt+Tab switcher.

MAIN FEATURES
- Adaptive free-flow layout based on real window proportions.
- Dedicated Desktop card.
- Keyboard and mouse navigation.
- Close buttons directly inside the switcher.
- Automatic addition and removal of opened and closed windows.
- Looping marquee for long window titles.
- Ukrainian and English interface.
- Light and dark settings/tray menu following the Windows app theme.
- Configurable scale, text size, spacing, rounding, highlight color, border, glow, animations and FPS limit.
- Multi-monitor support.

WHAT IS NEW IN 2.1.0
- Print Screen now behaves naturally while DesktopAltTab is open.
- Windows captures the complete desktop image first, including the live DWM previews and transparent overlay.
- DesktopAltTab then crops the clipboard image to the monitor containing the switcher.
- The visual design, transparency, focus behaviour and taskbar behaviour remain unchanged.

DEFAULT SETTINGS
- Card scale: 120%
- Text scale: 100%
- Background opacity: 20%
- Marquee speed: 120 px/s
- Card spacing: 5 px
- Inner padding: 0 px
- Corner rounding: 10%
- Highlight color: White
- Border thickness: 0 px
- Border glow: 0%
- Animation style: Soft
- FPS limit: Unlimited

INSTALLATION
1. Extract DesktopAltTab_2.1.0_Windows_x64.zip.
2. Move the extracted folder to a permanent location, for example:
   %LocalAppData%\Programs\DesktopAltTab
3. Run DesktopAltTab.exe.
4. Optionally enable Start with Windows from the tray menu.

SCREENSHOTS
- While DesktopAltTab is visible, press Print Screen.
- The clipboard image is cropped to the monitor containing DesktopAltTab.
- Paste it into Paint, Discord or another program with Ctrl+V.
- Normal Windows screenshot shortcuts continue to work outside DesktopAltTab.

BUILDING FROM SOURCE
1. Install the .NET 8 SDK.
2. Run build.bat.
3. The self-contained executable appears in:
   bin\Release\net8.0-windows\win-x64\publish

END USERS DO NOT NEED .NET
The release uses a self-contained single-file build. Friends and other users do not need the .NET Runtime, SDK or Visual Studio.

UNINSTALLATION
1. Disable Start with Windows from the tray menu.
2. Exit DesktopAltTab.
3. Delete the application folder.
4. Optionally delete %LocalAppData%\DesktopAltTab to remove settings and logs.

SUPPORTED SYSTEMS
- Windows 10 x64
- Windows 11 x64

SETTINGS AND LOG
- Settings: %LocalAppData%\DesktopAltTab\settings.json
- Log: %LocalAppData%\DesktopAltTab\DesktopAltTab.log

Created by Stas Gryazyuka with assistance from OpenAI ChatGPT.
