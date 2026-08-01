# DesktopAltTab

**A modern, customizable Alt+Tab replacement for Windows 10 and Windows 11.**

[Українська версія](README_UA.md)

## Preview

## 🎥 Demo

![DesktopAltTab Demo](media/DesktopAltTab.gif)

### Alt+Tab switcher

![DesktopAltTab Alt+Tab switcher](screenshots/alt-tab.jpg)

### Settings

![DesktopAltTab settings](screenshots/settings.png)

### Advanced settings

![DesktopAltTab advanced settings](screenshots/settings-advanced.png)

## Highlights

- Adaptive layout that follows the real proportions of each window
- Live DWM previews instead of static screenshots
- Dedicated **Desktop** card
- Full keyboard and mouse navigation
- Close buttons directly inside Alt+Tab
- Automatic updates when windows are opened or closed
- Adjustable card scale, title scale, spacing, padding and corner rounding
- Custom selection colors, border thickness and border glow
- Configurable animation style and FPS limit
- Smooth looping marquee for long window titles
- Ukrainian and English interface
- Light and dark theme support for settings and the tray menu
- Multi-monitor support
- Print Screen capture of the monitor containing DesktopAltTab
- Portable, self-contained Windows x64 build — end users do not need .NET installed

## What's new in 2.1.0

This is the first polished public release. It combines the stable adaptive layout, live previews, customization interface, performance improvements and multi-monitor Print Screen behaviour into one universal package.

## Download

Open **Releases** and download:

`DesktopAltTab_2.1.0_Windows_x64.zip`

## Installation

1. Download and extract the ZIP archive.
2. Move the extracted folder to a permanent location, for example:
   `%LocalAppData%\Programs\DesktopAltTab`
3. Run `DesktopAltTab.exe`.
4. Optionally enable **Start with Windows** from the tray menu.

No .NET Runtime or SDK is required for the release build.

## Controls

- `Alt + Tab` — open the switcher and move forward
- `Alt + Shift + Tab` — move backward
- Arrow keys — navigate between cards
- `Enter` — activate the selected card
- `Esc` — close DesktopAltTab without switching
- Mouse hover and click — select and activate a card
- `Print Screen` while DesktopAltTab is visible — capture the monitor containing the switcher

## Building from source

1. Install the .NET 8 SDK.
2. Run `build.bat`.
3. The self-contained build will be created in:
   `bin\Release\net8.0-windows\win-x64\publish`

Run `make_release.bat` to create the single ZIP used for GitHub, Reddit and friends.

## Uninstallation

1. Disable **Start with Windows** from the tray menu.
2. Exit DesktopAltTab.
3. Delete the application folder.
4. Optionally delete `%LocalAppData%\DesktopAltTab` to remove settings and logs.

## Supported systems

- Windows 11 x64
- Windows 10 x64

## Privacy

DesktopAltTab works locally, does not require an account and does not send user data anywhere.

## Notes

Windows SmartScreen may display a warning because the executable is not digitally signed. You can review the source code and build the application yourself.

## Author

Created by **Stas Gryazyuka** with assistance from OpenAI ChatGPT.
