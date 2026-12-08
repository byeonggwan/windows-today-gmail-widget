# Today Gmail widget for Windows

A lightweight Windows desktop widget that shows **today's emails from selected labels across all your Google accounts**, merged into one calm, glanceable list. Click any row to open the thread directly in Gmail.

Built on [BWUI](https://github.com/byeonggwan/bwui) (WPF on .NET Framework 4.x, zero external dependencies).

| Light | Dark |
|---|---|
| ![Today Gmail, light](docs/preview-light.png) | ![Today Gmail, dark](docs/preview-dark.png) |

## Features

- **Today's mail at a glance**: Shows emails received since local midnight (`00:00`), newest first, deduplicated by thread.
- **One-click open**: Clicking a row opens the exact thread in the right Google account (`?authuser=<email>#all/<threadId>`).
- **Per-account label filters**: Right-click → **Account label filters** (**계정별 라벨 필터**) to check only the system or custom labels you care about per account (OR union), plus an **Unread only** toggle.
- **Fast, low-resource delta sync**: Uses Gmail `history.list` (~500 bytes when unchanged) and `format=metadata` (never downloads message bodies or attachments). Polls every 1 minute by default (configurable: 30s / 1m / 3m / 5m; automatically doubled on battery).
- **Automatic midnight reset**: Clears the list at `00:00` (and on wake from sleep if the date changed) and starts fresh for the new day.
- **Multi-account & BWUI native**: Color dots per account, Compact / Regular / Wide sizes, Light / Dark / High Contrast themes, hover marquee for truncated subjects, DPAPI-encrypted tokens (`gmail.readonly`), and BWHub remote control.

## Build & Run

1. Enable **Gmail API** in your Google Cloud project and create a **Desktop app** OAuth client (or reuse your `TodayCalendar` OAuth client after enabling Gmail API).
2. Place `oauth-client.json` next to `build.ps1` (optional — if omitted, choose the file from the widget's right-click menu).
3. Build and run:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Run
```

Generate light/dark snapshots and WCAG contrast report:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Snapshots
```
