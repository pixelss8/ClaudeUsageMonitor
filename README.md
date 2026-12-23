# ClaudeUsageMonitor
A small desktop widget plus a taskbar (tray) meter for your Claude plan usage. It refreshes every minute.
Tray meter: the number is your current 5-hour session %. The icon fills from the bottom and turns green (under 50%), amber (50–79%) or red (80% and up). Hover over it to see the weekly % and when the session resets. Left-click it to show or hide the widget.
- Desktop widget: shows a bar for the session (5h) limit, the weekly limit and any per-model weekly limits, with reset times for each. It also shows Claude Code token totals for the last 5h and 7d. Drag it to move it. Right-click it for options.




 Run

```powershell
.\ClaudeUsageMeter.exe
```

To rebuild after editing `ClaudeUsageMeter.cs`, run `.\build.ps1`. It uses the C# compiler that ships with Windows, so nothing needs installing.

`.\ClaudeUsageMeter.exe --demo` runs with made-up numbers, for previewing the look.

## Right-click menu

Refresh now · Show desktop widget · Always on top · Lock position · Opacity · Show Claude Code token counts · Start with Windows · Open usage page on claude.ai · Exit

Settings are saved in `%APPDATA%\ClaudeUsageMeter\settings.ini`. "Start with Windows" adds or removes a value under `HKCU\...\CurrentVersion\Run`.

## Where the numbers come from

1. **Plan limits** come from the same endpoint Claude Code's `/usage` uses (`api.anthropic.com/api/oauth/usage`). The app signs in with the token Claude Code keeps in `%USERPROFILE%\.claude\.credentials.json`. It reads the token fresh on every refresh and sends it only to api.anthropic.com. It never stores or logs the token. If the token has expired, open Claude Code once and it will refresh. The widget keeps showing the last good numbers, with an amber note. This endpoint isn't a documented public API, so it could change.
2. **Claude Code tokens** are counted locally from `%USERPROFILE%\.claude\projects\**\*.jsonl` (input + output + cache tokens). Only the new lines are read on each refresh, and nothing goes over the network.

Note: with "Always on top" off, Windows' Show Desktop (Win+D) hides the widget along with other windows. Turn on "Always on top" if you want it to stay visible.
