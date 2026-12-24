# Writing InfiniDesktop plugins

For the concepts — the three ways to show content (display list, pictures, GPU textures), dual mode (plugin or
standalone), plugins on other computers, performance, testing and shipping — read [GUIDE.md](GUIDE.md).

A plugin is a small program that draws inside a window on InfiniDesktop's canvas. It never opens a window of its own:
InfiniDesktop starts it, tells it when one of its windows appears, changes size or gets a click, and the plugin answers
with a **display list**: rectangles, lines, text and pictures. InfiniDesktop draws that as part of the canvas, at any
zoom, on the map and in portals.

The conversation is plain JSON messages over a named pipe ([docs/plugin-protocol.md](../docs/plugin-protocol.md)), so
any language that can open a pipe and write JSON works. There are SDKs for three:

| Language | Where | What you need |
|---|---|---|
| **C#** | [InfiniDesktop.PluginSdk](InfiniDesktop.PluginSdk) | .NET Framework 4.8. The reference: InfiniDesktop and its bundled plugins (`plugins/`) use it. |
| **C++** | [cpp/](cpp/README.md): one header, `InfiniDesktopPlugin.h` | A C++17 compiler: MinGW-w64 g++ or Visual Studio. No other libraries. |
| **Python** | [python/](python/README.md): one module, `infinidesktop_plugin.py` | Python 3.8 or newer. Standard library only. |

All three work the same way: a `Plugin` class whose handlers (`OnAttach`, `OnResize`, `OnPointer`, …) run one at a time
on one thread, and an `Instance` per window with `Present(display list)`, `SaveState`, `SetTitle` and so on.

## A plugin's folder
```
MyPlugin\
  plugin.json        what it's called, what to run, its default size
  MyPlugin.exe       (or my_plugin.py and infinidesktop_plugin.py)
  icon.png           optional
```
`plugin.json`:
```json
{
  "id": "yourname.myplugin",
  "name": "My plugin",
  "version": "1.0",
  "executable": "MyPlugin.exe",
  "defaultWidth": 300, "defaultHeight": 200
}
```
The other options (`titleBar`, `fileTypes`, `keepAlive`, `rightClick`, `allKeys`, …) are in
[docs/plugin-protocol.md](../docs/plugin-protocol.md#manifest-pluginjson).

## Trying it
1. **Without InfiniDesktop:** `PluginHarness.exe C:\path\to\MyPlugin` (in the SDK download's
   `PluginHarness` folder). It starts the plugin as InfiniDesktop would, opens two windows of it, sends clicks, keys and a file drop,
   closes them, and checks every message the plugin sends: wrong field types, invisible colors, pictures of the wrong
   size, a missing redraw after a resize. `--trace` prints every message; `--watch 5` keeps a window open for 5 seconds.
2. **In InfiniDesktop:** copy the folder to `%LOCALAPPDATA%\InfiniDesktop\plugins\`, then right-click the canvas ▸
   *Add* ▸ your plugin. The first time, InfiniDesktop asks whether to run it (and again whenever its code changes).
   Its messages and problems go to InfiniDesktop's log (`InfiniDesktop.log` next to `InfiniDesktop.exe`); a plugin's
   `Log(...)` lines go there too.

## The examples
The same two examples in every language, so they can be compared side by side:

| Example | Shows |
|---|---|
| **Clock** | a timer, redrawing only while visible, resizing, a click, saved state |
| **Counter** | a button (pressed, hover), dropped files, a picture, measuring text, the title bar text, saved state |
| **Plasma** (C++) | an animation in shared memory: big or fast pictures without going through the pipe |

C++: [cpp/examples](cpp/examples) (`build.cmd` builds them). Python: [python/examples](python/examples). C#: the bundled
plugins in [plugins/](../plugins) (ImageViewer is the smallest).

## Rules of thumb
- **Draw only when something changed.** InfiniDesktop keeps your last display list and redraws it itself (panning,
  zooming, the map); `Present` again only when your picture changes.
- **Stop animating when `Visible` is false** (minimized, far outside the view, or the canvas is covered). Leaving its
  desktop detaches the window instead.
- **Colors are 0xAARRGGBB**: `0xFF` in front is opaque. `0x3366CC` alone is fully transparent. (The harness warns.)
- **Keep per-window data per window.** One process serves all of a plugin's windows.
- **Pictures:** for a few, `StoreImage`; for big or fast-changing ones, a shared picture (C#, C++).
