# Settings you change in the settings file

Most settings are in the control panel's **Settings** tab. A few small ones aren't, so the panel doesn't keep
growing; you change them in the settings file instead:

`%LOCALAPPDATA%\InfiniDesktop\settings.json`

- **Edit it while InfiniDesktop isn't running.** Use the tray icon's Exit, or the surface's Exit. A running copy
  writes the file whenever a setting changes, and would replace your edit.
- **Every value is written out with its default,** so you can see what there is.
- **A missing or invalid value** falls back to its default the next time InfiniDesktop starts.
- **To start over** on a section, delete the whole section; it's written back with its defaults.

## MapLook: the boxes on the maps

How the boxes drawn on the control panel's map and the corner map look. Each box shows its name inside, cut short
with "…" at the box's width.

```json
"MapLook": {
  "OtherComputers": { "Color": "#5CD178", "Outline": "Solid",  "OutlineOpacity": 0.45, "FillOpacity": 0.03, "LabelOpacity": 0.5 },
  "OtherMonitors":  { "Color": "#9CC2FF", "Outline": "Dashed", "OutlineOpacity": 0.55, "FillOpacity": 0.05, "LabelOpacity": 0.5 },
  "Bookmarks":      { "Color": "#F0C060", "Outline": "Dotted", "OutlineOpacity": 0.55, "FillOpacity": 0.08, "LabelOpacity": 0.55 }
}
```

**The three boxes:**
- **OtherComputers:** where another computer is looking on a desktop folder you sync between computers.
- **OtherMonitors:** where your other monitors are looking, when they show the same desktop.
- **Bookmarks:** your saved views. A bookmark on every desktop gets a ★.

**Their values:**

| Value | Meaning |
|---|---|
| `Color` | `"#RRGGBB"`, or `"#AARRGGBB"` (the AA part then also fades everything below). |
| `Outline` | `"Solid"`, `"Dashed"`, `"Dotted"` or `"None"`. |
| `OutlineOpacity`, `FillOpacity`, `LabelOpacity` | From `0` (invisible) to `1` (full colour). A `LabelOpacity` of `0` hides the names. |

Your own view, the bright blue box, isn't affected.

## Renderer: how the canvas reaches the screen

```json
"Renderer": "Auto"
```

| Value | Meaning |
|---|---|
| `"Auto"` | A swap chain (the default): the canvas is shown straight through DirectX, paced by the screen. WPF's path is used instead over Remote Desktop, and before Windows 8.1. |
| `"SwapChain"` | Always the swap chain. |
| `"WPF"` | Always WPF's path. Try it if the canvas ever shows wrongly, and tell us. |

If the swap chain fails while running, InfiniDesktop switches to WPF's path by itself for the rest of the run (the log
says so).

## ShowDotFiles: files whose names start with a dot

```json
"ShowDotFiles": false
```

Off (the default): files and folders whose names start with a dot (`.chatindex.json`, `.gitignore`) aren't shown on the
canvas, like hidden files. `true` shows them. Takes effect at the next start.

## UpdateFolder: where new packages are looked for

```json
"UpdateFolder": "D:\\Packages"
```

Besides Downloads and the Desktop, InfiniDesktop looks here for a newer `InfiniDesktop*.zip` (at start, then every
minute) and offers it: a notice, and *Install update…* at the top of the tray menu. Empty (the default): only Downloads
and the Desktop. A synced folder brings the offer to every computer. Backslashes are doubled in JSON.
Takes effect at the next start. An older version than the one running isn't offered.

## WindowStrip: replaced by the taskbar settings

An early switch for the taskbar. Its edge is now chosen on the control panel's
Settings tab (*Display ▸ Taskbar*) and saved as `TaskbarPosition`; until you choose, `"WindowStrip": false` still means
Off. You don't need to edit either by hand.

```json
"TaskbarPosition": "Bottom",
"TaskbarAutoHide": true,
"TaskbarPins": ["infinidesktop.imageviewer", "DESKPC/infinidesktop.vncviewer"]
```

Each monitor can have its own edge: `MainTaskbarPosition` for the main one, `TaskbarPosition` inside a
`MonitorViews` entry for another; `TaskbarPosition` here is for those without. `TaskbarButtons` (`Shown`, `All`, `Off`)
and `TaskbarButtonsUncover` are the buttons on Windows' own taskbar. All are on the Settings tab.

`TaskbarPosition`: `Bottom`, `Left`, `Right` or `Off`. `TaskbarAutoHide`: hidden until the pointer rests at that edge.
`TaskbarPins`: plugins pinned to the taskbar on every desktop, in order (a plugin's id; another computer's as
`COMPUTER/id`). Pins for one desktop only are saved in that desktop's layout file (`TaskbarPins`).

## CopyChangesOnly and PauseWhenCovered: switches for finding a flicker

```json
"CopyChangesOnly": true,
"PauseWhenCovered": true
```

Both are on by default and save graphics work. If the canvas flickers or jumps for a frame, turn one off at a time
(restart InfiniDesktop after each change) to see which is the cause:
- `CopyChangesOnly: false`: the whole picture goes to the screen every frame (more GPU work).
- `PauseWhenCovered: false`: a monitor hidden by a maximized or full-screen window is still drawn.

## FrozenSeconds and RestartAfterCrash: starting again by itself

```json
"RestartAfterCrash": true,
"FrozenSeconds": 20,
"StartAtLogin": false
```

`RestartAfterCrash` and `StartAtLogin` are on the control panel's Settings tab (*Starting*). `FrozenSeconds` is only
here: how long the canvas may stop answering before the watcher ends it and starts it again (10 to 600; `0`: freezes
aren't checked, only crashes). The watcher's own log is `%LOCALAPPDATA%\InfiniDesktop\watcher.log`.

## LayoutHistoryDays: how many daily copies of each layout are kept

```json
"LayoutHistoryDays": 7
```

On the first change of each day, the layout as it was before is copied to
`%LOCALAPPDATA%\InfiniDesktop\history\<desktop>\<date>.json`. This keeps the newest 7 (0 to 60; `0`: no copies). Canvas
menu ▸ *This desktop* ▸ *Restore arrangement from* lists them.
