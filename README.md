# OS Notifications for Melvor Idle 2

A standalone **Melvor Mod Loader** mod that forwards Melvor Idle 2 notifications and idle/combat alerts to native **Windows 10 & Windows 11** OS toast notifications.

## Features

- **Three Notification Styles** — Choose between:
  - **Melvor Overlay (Parchment)** — Custom desktop toast rendered with Melvor Idle 2's notched card art in warm parchment, 2× supersampled typography, bilinear skill/item icons, smooth stacking, hover-to-pause, exact duration (1–30s), and truly persistent Idle alerts.
  - **Melvor Overlay (Dark)** — Matching dark weathered charcoal variant with crisp light parchment typography.
  - **Windows Native** — Standard Windows 10 & 11 Action Center toasts via Win32 `Shell_NotifyIconW`.
- **Zero External Dependencies** — Single `.dll`, zero registry edits, zero Start Menu shortcuts.
- **In-Game Icons** — Displays Melvor's actual skill, item, currency, mastery, and combat icons inside Windows toasts.
- **Click-to-Focus & Taskbar Flash** — Clicking a Windows notification (or double-clicking the tray icon) restores and brings Melvor Idle 2 directly to the foreground.
- **Persistent Idle Alert** — When your character goes idle while unfocused, the taskbar icon flashes orange and the Idle notification stays visible until you click it or focus Melvor Idle 2.
- **Notification Duration & Rate Limiting** — Configurable global display duration (ignored for the persistent Idle alert) plus global and per-category cooldowns.
- **Per-Category Toggles** — Independently enable or disable:
  - *Bank & Combat Supplies (Default ON):* Bank Full (100%), Low Bank Space (99%+), Low Food (configurable threshold), Out of Food, Out of Runes or Ammo.
  - *High-Signal Alerts (Default ON):* Skill Level Up, Announcements (Quest Completed, Mastery Rank Up, etc.), New Item Found, Quest Step Completed, Mastery Guild Task Completed, Player Died in Combat, Character Went Idle.
  - *Optional / High-Frequency (Default OFF):* Quest Goal Completed, Item Gained, Currency Gained, Music Track Changed.
- **Offline Progress Safe** — Automatically ignores events while offline progress is being computed.

## Installation

**Requirements:**
- Melvor Idle 2 (tested with `.NET 10` build)
- [Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader) (0.2.0+ / tested with 0.3.0)
- Windows 10 or Windows 11

**Steps:**
1. Copy `release/OSNotifications.dll` into your game folder at:
   ```
   <Melvor Idle 2>/mods/OSNotifications/OSNotifications.dll
   ```
2. Launch Melvor Idle 2.
3. Open the **Mods** menu (`F1`) → **OS Notifications** to configure and save your settings.

Settings are saved to `mods/OSNotifications/settings.json`. To uninstall, delete the `mods/OSNotifications/` folder.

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
