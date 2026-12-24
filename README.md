# InfiniDesktop

**Your Windows desktop as one big canvas, and any folder can be a desktop.** Drag it to move around, group icons in
zones, keep small live tools beside your files, and find your way with a map.

**This is a working demonstration of an idea.** You can use it every day (I do), but it's here to show what a desktop
could be, not as a finished product.

> **Who made this:** I'm not a professional programmer. I've had these ideas for a long time, and Claude Code
> (Anthropic's coding AI) made it possible to build them: the ideas, the decisions and the daily testing are mine, and
> Claude Code wrote the code. [You're welcome to take it further](#take-it-further).

![A desktop full of icons above the usual Windows 11 taskbar: loose groups, two zones, pictures, a small open document and a note; the map in the corner shows the groups beyond the screen](docs/images/canvas.png)

*The desktop: loose groups, two zones, a note and an open document. The map in the corner shows the rest of the canvas.*

## What it does

- **Your screen is a viewport onto a bigger canvas.** The desktop is much larger than your monitor, and you scroll
  through it by dragging it. Let go while moving and it glides.
- **Any folder is a desktop.** Wheel into a folder and it opens as its own canvas, with its own layout and background.
  The wheel on an empty spot goes to the next folder beside it.
- **Portals** are windows into another folder's desktop, placed on this one. You can look around in them and drag files
  in and out.
- **Zones** group icons, and can sort files into themselves by rules. **Wells** move whatever you drop on them into a
  folder.
- **Every icon can have its own size,** from small to jumbo, and its own picture.
- **Virtual desktops** gather files from anywhere without moving them.
- **Finding things:** a map, bookmarks, dots at the screen's edge for icons outside the view, and a **fisheye** view
  that shows the whole canvas with the middle at full size.
- **Plugins** are small windows living on the canvas: a document viewer (Markdown, text, PDF), an image viewer, a VNC
  viewer, a window list, network speed. You can write your own in C#, C++ or Python, using the provided
  **[Plugin SDK and examples](sdk/README.md)**.
- **Multi-monitor aware:** each monitor can show its own desktop, at its own scale, or be left as it was.
- **Usable by touch:** pan, open and move icons with a finger. The control panel is made for a touchscreen, and can fill
  a small one beside your main monitor.
- **Multi-PC aware:** several computers can share one desktop through a synced folder, each with its own view, and you
  can see on the map where the others are looking. Plugins can run on one PC and show on another.

**[All the features in more detail](docs/features.md)**, including how to share a desktop between PCs.

![More of the same desktop: a zone, groups of files, and a portal showing the Rovers folder](docs/images/portal.png)

*Another part of the same desktop, with a portal (top right) into the Rovers folder.*

![Fisheye: icons in the middle at full size, shrinking to dots towards the edges, so icons from the whole canvas are in view](docs/images/fisheye.png)

*Fisheye: the middle at full size, everything else squeezed in around it, down to colored dots.*

### Light on your PC: check it yourself

InfiniDesktop draws only when something changes. **When nothing changes, it uses close to 0% CPU and 0% GPU,** even on a
small, low-powered mini PC. Don't take my word for it: open Task Manager, leave the desktop alone, and look for
InfiniDesktop.

Memory is low too, around **50 MB**. Background pictures and custom icon pictures add to that, and each open plugin is a
small program of its own.

### Private: nothing is collected

**No accounts, no ads, no tracking, no usage statistics, and nothing is sent to anyone.** InfiniDesktop never contacts
the internet, not even to look for updates. It talks to another computer only if you set that up yourself (the VNC viewer,
or plugins from your other PCs). The source is here for anyone to check. Plugins made by others are their own programs, so
ask their makers.

Your files stay where they are. Arranging icons changes only a small hidden file (`.infinidesktop.json`) in that folder.
Dropping files into a folder, a well or another desktop does move or copy them, as in Explorer.

## Install

**You need** Windows 10 or 11, 64-bit. Nothing else: it uses the .NET Framework 4.8 that Windows has.

1. Download the newest InfiniDesktop zip from [Releases](https://github.com/qutioe/InfiniDesktop/releases) and unzip it somewhere permanent, such as
   `C:\Apps\InfiniDesktop`.
2. Run `InfiniDesktop.exe` (in `InfiniDesktop\net48`). It isn't signed, so Windows may warn you: *More info ▸ Run
   anyway*, if you trust it.

**The first time, it opens in a window** and leaves your real desktop alone. A welcome card has the next steps, for when
you like it:

3. **Use as my desktop.** (Later: right-click an empty spot ▸ *Settings…* ▸ *Display* ▸ *Where the canvas lives*.)
4. **Hide Explorer's icons**, so you don't see everything twice. They come back when InfiniDesktop closes. (Later:
   right-click an empty spot ▸ *Canvas view*.)
5. With several monitors, turn the others on under **Settings ▸ Display ▸ Monitors**.

**To stop it:** right-click its icon by the clock ▸ *Exit*.

**To remove it:** Settings ▸ *Starting* ▸ **Remove InfiniDesktop's traces…** shows what it left on the computer and
removes what you tick (files go to the Recycle Bin). Then delete the program's folder.

## First steps

| To | Do this |
|---|---|
| Move around | Drag an empty spot |
| Open a folder as a desktop | Wheel forward over it. Backspace goes up |
| Select several icons | Shift+drag |
| Make a zone | Alt+drag an empty spot |
| Add a plugin, note, well or virtual desktop | Right-click an empty spot |
| Open the control panel (map, desktops, windows, settings) | Win+Alt+Space |
| Undo moving things | Ctrl+Z |

A small **hints** card shows what the mouse and keys do wherever you point. Its ✕ turns it off.
[docs/using-infinidesktop.md](docs/using-infinidesktop.md) lists every control.

## Good to know

- **It depends on how Windows builds its desktop,** which Microsoft doesn't document. A Windows update can break it; if
  that happens, exit InfiniDesktop and the normal desktop is there.
- **Plugins are programs** with the same access to your files as any other. You're asked before one runs the first time,
  and again when it changes. Allow only those you trust.
- **Plugins from other computers are off** until you turn them on. That connection is **not encrypted**, and computers
  are recognized only by address: use it on a home network or VPN, never a public one.
- Tested mostly on Windows 11 with 4K monitors. Windows 10 and two-finger touch gestures have had little testing.

## Take it further

This is a demonstration, and I'd be glad to see others go beyond it.

- **Build on it.** Fork it, improve it, or use it as the starting point for something better. If you're a professional
  programmer who likes the idea, please run with it. The [license](#license) asks only that what you distribute stays
  open too.
- **Test it.** One person's daily use doesn't find every bug. Other Windows versions, monitor setups, touchscreens and
  shared desktops need trying most. When you report a bug, include what you did, what happened, and the text from
  *About InfiniDesktop* (its icon by the clock) ▸ *Diagnostics…*: versions, graphics card, monitors and the log, with
  paths and names taken out. Look it over before you send it.
- **Report bugs** under [Issues](https://github.com/qutioe/InfiniDesktop/issues).
- **Suggest things and ask questions** in [Discussions](https://github.com/qutioe/InfiniDesktop/discussions). I do this in
  my spare time, so I may be slow to answer and can't promise to fix or add anything. If something matters to you, don't wait for me: change it in your own copy, and
  send a pull request if you'd like to share it.

## Build it yourself

With the [.NET SDK](https://dotnet.microsoft.com/download) 8 or newer:

```
dotnet build -c Release
dotnet test tests/InfiniDesktop.Tests -c Release
```

The program is `bin/Release/net48/InfiniDesktop.exe`. The tests also build the C++ examples if `g++` is installed, and
run the Python ones if Python is. `tools/release/make-release.ps1` makes the two release zips.
[docs/architecture.md](docs/architecture.md) is a guide to the code.

## Credits and prior art

Many of these ideas came first from decades of research on user interfaces, such as Pad and Pad++, fisheye views, Rooms,
and Data Mountain. [docs/credits.md](docs/credits.md) names the work each feature builds on.
The libraries it uses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

InfiniDesktop isn't related to InfiniDesk, a Mac app with a similar name.

## License

InfiniDesktop is free software under the **GNU General Public License, version 3** ([LICENSE](LICENSE)): you may use,
study, change and share it, at work too. If you distribute something built from it, that must be under the GPL as well,
with its source.

**It will stay free.** I will never make a paid or commercial version of InfiniDesktop. The license also keeps others from
turning it into a closed product.

The **plugin SDKs** in [sdk/](sdk) are under the **MIT license** ([sdk/LICENSE](sdk/LICENSE)), so your plugin can have
any license, including a closed or paid one.
