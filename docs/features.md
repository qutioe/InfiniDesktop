# InfiniDesktop's features in more detail

What it can do and why you might want it. For every mouse action and key, see
[Using InfiniDesktop](using-infinidesktop.md); to install it, the [README](../README.md).

- [The canvas](#the-canvas)
- [Folders as desktops](#folders-as-desktops)
- [Organizing](#organizing)
- [Finding your way](#finding-your-way)
- [Plugins](#plugins)
- [Several monitors](#several-monitors)
- [Touch](#touch)
- [One desktop on several PCs](#one-desktop-on-several-pcs)
- [Using another PC from this one](#using-another-pc-from-this-one)
- [Safety nets](#safety-nets)
- [Resources and privacy](#resources-and-privacy)

## The canvas

Your screen is a viewport onto a much bigger surface. Drag an empty spot to move the surface under it, and let go while
moving to glide. You can also have it move along one axis at a time, or a page at a time.

It can replace your desktop, or run in an ordinary window, one that stays below the others, or one that stays on top.

## Folders as desktops

- **Every folder can be one.** Wheel into a folder's icon and you're on its canvas. Go up with Backspace, or click a
  name in the path at the top.
- **Each has its own layout, background and bookmarks,** saved in a small hidden file in that folder.
- **A stack of desktops:** your Desktop folder, your drives, folders you pin and virtual desktops. They're on the
  control panel's Desktops tab. The wheel on an empty spot goes to the next folder beside this one, or through the
  stack if you choose that in Settings.
- **Virtual desktops** hold references to files and folders from anywhere. The files stay where they are. Fill one by
  hand, from Explorer's *Send to*, or by rules (a folder, a name pattern, an age). One called *New files* comes ready
  made and shows what's new in Downloads.
- **The next desktop can show through** behind this one, blurred, with a parallax effect: it moves more slowly than your
  icons as you drag, so it looks farther away.

## Organizing

- **Icon sizes, per icon:** small, medium, large, extra large or jumbo. Make what matters big. An icon can also get a
  picture of your choice; the file isn't changed.
- **Zones:** named areas for icons, free or on a grid. They can collapse to a small bundle, and can collect matching
  files by a rule.
  - **New-files zones:** one of the built-in rules collects files while they're new, and lets them go once you've opened
    them or after some days (the files themselves stay where they are). The ready-made *New files* desktop (above) does the same for Downloads.
- **Wells:** drop files on one and they move into its folder. Good for clearing a crowded desktop.
- **Portals:** a window into another folder's desktop, placed on this one. Move around in it, open things, drag files in
  and out, or make it full screen.
- **Notes and labels** written straight on the canvas.
- **Line up, snap to a grid,** and Windows' own icons (This PC, Recycle Bin and the rest).
- **Everything Windows' desktop shows,** including the shortcuts installers put there for all users of the computer.
- **Backgrounds** for each desktop: a colour or a picture, fixed or moving with the canvas.

## Finding your way

- **The map** shows the whole desktop and where you are on it. Drag the outline, or tap to glide somewhere.
- **The control panel** (Win+Alt+Space) holds the map, your desktops, the open windows and the settings. It can float,
  dock to an edge, or fill a monitor.
- **Bookmarks** save a view, on one desktop or on all.
- **Edge dots** point to icons outside the screen.
- **Fisheye** shows the whole canvas at once: true size in the middle, squeezed towards the edges.

## Plugins

A plugin is a separate program shown in a window on the canvas, so if one crashes the desktop doesn't. Included: a
document viewer (Markdown, text, PDF), an image viewer, a VNC viewer, a window list, network speed, and a graphics demo.

- Windows can have a title bar or no frame at all, be minimized, or be pinned to the screen.
- They get buttons on Windows' own taskbar, with a live picture.
- **Live windows** show a moving picture of another program's window on the canvas. Most ordinary programs work; ones
  with many pop-up windows may not show correctly.
- Write your own in C#, C++ or Python, using the provided **[Plugin SDK and examples](../sdk/README.md)**, or in any other
  language through [the protocol](plugin-protocol.md).

## Several monitors

- Each monitor can show its own desktop, or the same one as another, looking somewhere else.
- Each uses its own scale, so a 4K and an 8K monitor side by side both look right.
- Turn the canvas off on any monitor (at least one keeps it); that one then shows Windows' own desktop.
- InfiniDesktop's own taskbar can sit on a different edge of each monitor.

## Touch

- **On the canvas:** tap to open, drag to pan, hold and drag to move an icon, hold for the menu. Two-finger gestures go
  in and out of folders; they've had little testing.
- **On the control panel:** big buttons, and a finger there doesn't move the mouse pointer or take the keyboard from the
  program you're typing in. A small touchscreen beside your main monitor suits it well.

## One desktop on several PCs

A desktop is a folder, and its layout is a file inside it. So if a sync program keeps the folder the same on two PCs,
both show the same desktop. InfiniDesktop does no syncing itself.

### Setting it up

1. **Choose a sync program** that keeps a real folder on each PC: Syncthing or Resilio Sync, for example. It must also
   sync **hidden files**.
2. **Install InfiniDesktop on each PC,** the same version.
3. **In your sync program** (not in InfiniDesktop, which has no sync function), choose a folder to keep the same on both
   PCs. A new one, such as `Shared desktop`, is the easiest to try. Let the first sync finish before you arrange things.
4. **In InfiniDesktop, open that folder as a desktop** on each PC by wheeling into it. Pin it to have it in the stack.
5. **Arrange something on one PC.** It appears on the other (through your sync program) as soon as the change has been
   carried over, even if the desktop is open there.

Keep a backup. With syncing, **a file deleted on one PC is deleted on the others too.**

### What's shared, and what isn't

| Shared by all the PCs | Each PC's own |
|---|---|
| The files and folders | Where you're looking, also inside portals |
| Icon positions and sizes | Settings, and which monitor shows what |
| Zones and their rules, wells, notes | Virtual desktops |
| Portals and plugin windows: where they are, how big | Pictures you chose for backgrounds, icons and wells: the picture itself stays on the PC where you chose it |
| Bookmarks | |

- **Everyone keeps their own view.** Panning on one PC never moves the other. The map shows where the other PCs are
  looking, as a green box with the PC's name.
- **Plugins** on a shared desktop run on whichever PC shows it, unless they belong to a particular PC (below). A plugin
  showing a file remembers the file's full path, so it finds it only if the path is the same on both PCs.
- **Wells and portals** also point to full paths.

### If two PCs change it at once

The layouts aren't merged. The one saved last is used, a notice tells you, and the other is kept beside it in the folder
as a hidden `.infinidesktop.json.conflict-…` file (the newest three). For everyday use, arranging on one PC at a time
avoids this. Your files aren't affected.

The author shares a desktop between two PCs this way. Other sync programs and more than two PCs need trying; reports are
welcome.

## Using another PC from this one

**InfiniDesktop Agent** is a small program for the other PC. It connects to InfiniDesktop here, and then:

- **its plugins run there and show here,** such as a list of that PC's windows;
- **a machine area** stands for that PC on your canvas: is it on, how busy it is, and its plugins together. Drop files on
  its name to copy them there;
- **remote wells** copy what you drop into a folder you chose on that PC;
- it can send files back here.

> **The connection isn't encrypted,** and PCs are recognized only by their address. Use this on a home network or VPN you
> trust, never on a public network, and don't open its port to the internet. Everything about it is off until you turn
> it on.

### Setting it up

1. **Here:** Settings ▸ Computers ▸ *Accept plugins from other computers*. Windows Firewall asks the first time.
2. **On the other PC:** unzip InfiniDesktop there and run `agent\InfiniDesktop.Agent.exe`. Add this PC's address or name.
3. **Here:** you're asked whether to allow that PC. Check the address before you say yes.
4. Right-click an empty spot ▸ *Add*: the other PC's plugins are listed with its name, and so is *Machine area for*.
5. **For files,** turn on *Accept files* on the side that receives them: in the agent's window there, and in Settings ▸
   Computers here.

To see and control the other PC's screen, run a VNC server on it (such as UltraVNC or TightVNC) and use the VNC viewer.

## Safety nets

- **Ctrl+Z** undoes moving and arranging.
- **Deleting has a countdown** in which you can take it back; after that, files are in the Recycle Bin as usual.
- **Daily copies of each layout** are kept for a week, so you can go back to an earlier arrangement.
- **If InfiniDesktop crashes or freezes,** it starts again by itself.

## Resources and privacy

**Close to 0% CPU and GPU when nothing changes,** even on a small, low-powered mini PC, and around 50 MB of memory.
Background pictures, custom icon pictures, more or bigger monitors, and open plugins add to the memory. A plugin that keeps
moving, like a clock or a live window, uses what its drawing needs. Task Manager shows it all. The second, tiny
InfiniDesktop process there is the watcher that starts it again after a crash.

**Nothing is collected or sent.** There's no code in InfiniDesktop that contacts a web address. Its settings, log and
layouts are files on your PC. Network connections happen only for what you set up: the VNC viewer, and other PCs running
InfiniDesktop Agent.
