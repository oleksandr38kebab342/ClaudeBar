# ClaudeBar

*[Українська](README.uk.md)*

A small Windows widget that shows, right on your taskbar, what your AI agents are doing: which one is **working**, which one is **done**, and which one is **waiting for your answer**. Plus your Claude usage limits in percent and when they reset.

<!-- Screenshot: drop the file next to this one and uncomment the line -->
<!-- ![ClaudeBar](screenshot.png) -->

---

## Why

With several chats open at once — in VS Code, in the Claude app, in a terminal — it is hard to tell where to look. An agent may have finished five minutes ago, or it may be sitting there waiting for permission, and you have no idea.

ClaudeBar collects all those chats into one always-visible list, so you don't have to cycle through windows.

---

## What it shows

**Chats** — grouped by app (Claude, Antigravity, DeepSeek):

| Indicator | Meaning |
|---|---|
| 🔵 spinning blue ring | working, with elapsed time |
| 🟢 green dot | done, with how long ago |
| 🟡 pulsing amber dot | needs your answer or permission |

**Claude limits** — the 5-hour window, the weekly one, and the per-model one: percentage, bar, and reset time.

**Tray icon** — overall state as a color, plus the 5-hour limit percentage.

---

## Install

1. Download `ClaudeBar.exe` from [Releases](https://github.com/oleksandr38kebab342/ClaudeBar/releases/latest).
2. Run it.

That's it. Nothing to install, nothing to configure. The widget finds your installed agents on its own and tells you which ones it found on first run.

**Requires:** Windows 10 or 11 (.NET Framework 4.8 is already built in).

> **Windows warning on launch.** The file is not signed with a paid certificate, so SmartScreen will say "Windows protected your PC" → click "More info" → "Run anyway".

---

## Using it

| Action | What it does |
|---|---|
| Click a row | brings that chat's window to the front |
| Hover | tooltip with the full state and project folder |
| Drag | move the widget anywhere |
| Right-click | settings menu |
| Click the tray icon | hide / show |

**In the menu:** compact view, sound on completion, start with Windows, language (auto / Ukrainian / English), dock back to the taskbar, diagnostics, exit.

Autostart is enabled on first run — you can turn it off in the same menu.

---

## How it works

The widget **has no login of its own, never reads your token, and sends nothing anywhere**. It only reads local files the agents already write to disk:

| What | Where |
|---|---|
| Claude Code chats | `%USERPROFILE%\.claude\sessions\*.json` |
| Claude limits | `%USERPROFILE%\.claude.json` → `cachedUsageUtilization` |
| DeepSeek Harness chats | `%USERPROFILE%\.dsh\storages\session_projcache\sessions\*.json` |
| Antigravity chats | `%USERPROFILE%\.gemini\antigravity\` (presence + transcript) |

Agents are detected **by their data folders in your user profile**, not by where they are installed — so it makes no difference which drive the apps live on. The check runs continuously: an agent installed later shows up by itself, with no restart.

Claude Code only refreshes its cached limits when a session starts, so every few minutes of activity ClaudeBar asks it to re-read them (`claude … get_usage`). **No model call is made and no quota is spent.**

---

## Limitations

- **Limits are Claude-only.** DeepSeek and Antigravity don't write theirs to disk.
- **Regular claude.ai chats** (not Claude Code) leave no local files, so their status cannot be seen.
- **These file formats are undocumented** and may change with a new agent release. The widget won't crash — it will say what it can't read, with details under "Diagnostics".
- Interface languages: Ukrainian and English.

---

## Building from source

No extra tooling needed — it builds with the C# compiler that ships with Windows:

```
build.cmd
```

| File | What it is |
|---|---|
| `ClaudeBar.cs` | all the code, one file |
| `build.cmd` | builds `ClaudeBar.exe` |
| `ClaudeBar.ico` | the icon |

Settings and the error log live in `%APPDATA%\ClaudeBar\`.
