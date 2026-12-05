# MI2 Notifications for Melvor Idle 2

A standalone **Melvor Mod Loader** mod that displays Melvor Idle 2 notifications and idle/combat alerts as crisp, Melvor-styled desktop toast overlays on **Windows 10 & Windows 11**.

<img width="1166" height="731" alt="mi2_notif" src="https://github.com/user-attachments/assets/8e72564e-b61f-40ff-abe0-f48a1160ab6b" />

## Features

- **Melvor-Styled Desktop Overlays** — Choose between **Dark** (default) and **Parchment** themes rendered directly with Melvor Idle 2's weathered notched card art, 2× supersampled typography, bilinear skill/item icons, smooth fade/stacking (up to 4 toasts), and hover-to-pause.
- **Multi-Monitor & 6 Screen Positions** — Choose which connected display monitor notifications appear on (or default to Primary Monitor) and pick from **Bottom Right**, **Bottom Left**, **Bottom Center**, **Top Right**, **Top Left**, or **Top Center**.
- **Opacity & Exact Duration Controls** — Adjust toast opacity (`20%–100%`) and display duration (`1–30s`, ignored for the persistent Idle alert).
- **Zero External Dependencies** — Single `.dll`, zero registry edits, zero Start Menu shortcuts, and no system tray clutter.
- **Click-to-Focus & Taskbar Flash** — Clicking a notification restores and brings Melvor Idle 2 directly to the foreground; clicking `×` dismisses it and stops the taskbar flash.
- **Persistent Idle Alert** — When your character goes idle while unfocused, the taskbar icon flashes orange and the Idle notification stays calmly on screen until you click it, dismiss it, focus Melvor Idle 2, or start a new action.
- **Rate Limiting** — Configurable global and per-category cooldowns, with an option for critical alerts (Death, Idle, Level Up, Bank Full, Out of Food, Out of Runes/Ammo) to bypass cooldowns.
- **Per-Category Toggles** — Independently enable or disable:
  - *Bank & Combat Supplies (Default ON):* Bank Full (100%), Low Bank Space (99%+), Low Food (configurable threshold), Out of Food, Out of Runes or Ammo.
  - *High-Signal Alerts (Default ON):* Skill Level Up, Announcements (Quest Completed, Mastery Rank Up, etc.), New Item Found, Quest Step Completed, Quest Goal Completed, Mastery Guild Task Completed, Player Died in Combat, Character Went Idle.
  - *Optional / High-Frequency (Default OFF):* Item Gained, Currency Gained, Music Track Changed.
- **Offline Progress Safe** — Automatically ignores events while offline progress is being computed.

## Installation

**Requirements:**
- Melvor Idle 2 (tested with `.NET 10` build)
- [Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader) (0.2.0+ / tested with 0.3.0)
- Windows 10 or Windows 11

**Steps:**
1. Copy `release/MI2Notifications.dll` into your game folder at:
   ```
   <Melvor Idle 2>/mods/MI2Notifications/MI2Notifications.dll
   ```
2. Launch Melvor Idle 2.
3. Open the **Mods** menu (`F1`) → **MI2 Notifications** to configure and save your settings.

Settings are saved to `mods/MI2Notifications/settings.json`. To uninstall, delete the `mods/MI2Notifications/` folder.

## Building from Source

Requires the **.NET 10 SDK**.

```powershell
dotnet build -c Release
```

If Melvor Idle 2 is installed outside the default Steam path, pass `GameDir`:

```powershell
dotnet build -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\Melvor Idle 2"
```

## License

MIT — see [LICENSE](LICENSE).
