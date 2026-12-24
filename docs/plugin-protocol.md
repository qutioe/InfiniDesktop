# InfiniDesktop plugin protocol, version 1

This is a language-neutral description of how a plugin process talks to InfiniDesktop. Any language that can open a
named pipe and read and write JSON can make a plugin.
- **SDKs** (thin layers over this document; [sdk/README.md](../sdk/README.md)):
  - **C#**: `sdk/InfiniDesktop.PluginSdk` (`Protocol.cs`, `Transports.cs`, `PluginBase.cs`). The reference: InfiniDesktop
    itself uses it, and so do the bundled plugins.
  - **C++**: `sdk/cpp/InfiniDesktopPlugin.h`, one header, C++17, no other libraries.
  - **Python**: `sdk/python/infinidesktop_plugin.py`, one module, standard library only.
- **Testing without InfiniDesktop:** `PluginHarness.exe <plugin folder>` (in the SDK download) starts a plugin as
  InfiniDesktop does, plays a short session with it and checks every message it sends.

## Shape
- A plugin is a **separate process**. One process serves **all instances** of that plugin, unless its manifest says
  `"processPerInstance": true`.
- It never shows a window. It sends a **display list** (rectangles, lines, text, images) per instance, and the host
  draws it as part of the canvas.
- **Coordinates are DIPs** (1/96 inch), with (0,0) at the instance's top-left. `scale` (device pixels per DIP) is
  provided so images can be supplied sharp.
- The host only redraws when a plugin sends new content. **Send `present` only when the picture changes.**

## Transport
Every message is one **frame**:

```
int32 jsonLength | int32 binaryLength | jsonLength bytes of UTF-8 JSON | binaryLength bytes
```

Both integers are little-endian. The JSON is one message object. The binary tail is empty except for `storeImage`, `echo` and `echoed`.
Limits: JSON ≤ 4 MB, binary ≤ 64 MB.

A plugin always talks to a **named pipe**: InfiniDesktop starts it with the command line `--pipe <name>`, and it connects
to `\\.\pipe\<name>` within 15 seconds. Only the current user can open the pipe.
- **Open it overlapped (asynchronous).** On a synchronous handle Windows runs reads and writes one at a time, so the
  read that waits for the host's next message would hold up every send. (In C, `CreateFile` with
  `FILE_FLAG_OVERLAPPED`; in Python, `_winapi.CreateFile` the same way; the SDKs do this.)
- **Plugins on another computer** (Phase 12) work the same: InfiniDesktop Agent on that computer starts the plugin with
  `--pipe` exactly like this and relays its messages to InfiniDesktop. The plugin can tell from the environment
  variable `INFINIDESKTOP_LINK` (the address InfiniDesktop was reached at); shared pictures and GPU textures, which need
  the same computer, aren't available then.

The plugin sends `hello` first. The host checks `Version` and closes the connection if it doesn't match.

## JSON
- **Field names are exactly as written here**, case-sensitive (`Type`, `Instance`, `Width`…). Field order doesn't
  matter; fields the host doesn't know are ignored.
- **A missing field means 0, false or empty.** Leave fields out rather than sending their default. **Never send
  `null` for a number or a flag**: the host can't read that message. (`null` for a string or a list is fine.)
- **Integer fields** (`Version`, `Code`, `Delta`, `Modifiers`, `ImageId`, `RequestId`, `Index`, `Size`, and in ops
  `Kind`, `Align`, `VAlign`, `ImageId`, `Color`) must be whole numbers (`1` or `1.0`, not `1.5`). Colors are unsigned
  32-bit: `4294967295` is `0xFFFFFFFF`. JSON has no hex numbers.
- Other numbers (coordinates, sizes, `Scale`) may have fractions.
- Strings are UTF-8. The host may write `\/` for `/`, `\u000a`-style escapes and exponents (`1E-07`); any JSON reader
  handles them.
- Text positions (`TextRun.Start`/`Length`, `hitTestText`'s `Index`) count UTF-16 code units, as Windows does: the same as
  characters except for emoji and other characters beyond U+FFFF, which count as 2.

## A session
```
plugin → {"Type":"hello","Version":1,"Name":"Clock"}
host   → {"Type":"attach","Instance":"3f2a…","Width":260,"Height":120,"Scale":1.5,"State":"seconds=off"}
plugin → {"Type":"present","Instance":"3f2a…","Ops":[{"Kind":2,"X":0,"Y":0,"W":260,"H":120,"Color":4279968304,"Radius":10},
          {"Kind":5,"X":0,"Y":0,"W":260,"H":86,"Text":"14:05","FontSize":50,"Bold":true,"Color":4293521141,"Align":1,"VAlign":2}]}
host   → {"Type":"pointer","Instance":"3f2a…","Kind":"down","X":120,"Y":40,"Code":1}
host   → {"Type":"pointer","Instance":"3f2a…","Kind":"up","X":120,"Y":40,"Code":1}
plugin → {"Type":"saveState","Instance":"3f2a…","State":"seconds=on"}
plugin → {"Type":"present", … }
host   → {"Type":"detach","Instance":"3f2a…"}
host   → {"Type":"shutdown"}
```
Each line is one frame (the 8-byte header, then the JSON). One process serves all the plugin's windows, told apart by
`Instance`.

## Messages
Each message has a `Type` field plus the fields listed below. Absent fields mean 0 / false / null.
`Instance` is an opaque id chosen by the host.

**Host → plugin**

| Type | Fields | Meaning |
|---|---|---|
| `attach` | Instance, Width, Height, Scale, State | An instance became live. `State` is whatever the plugin last saved for it (or null). Draw it now with `present`. |
| `resize` | Instance, Width, Height, Scale | Its size or pixel density changed. |
| `visibility` | Instance, Flag | Flag false: not on screen (minimized, far outside the view, or the canvas covered by other windows). Stop animating it. Leaving its desktop sends `detach` instead. |
| `pointer` | Instance, Kind (`down`/`move`/`up`/`leave`), X, Y, Code (1 left, 2 right — the right button only with `rightClick` in the manifest; 0 on `move` and `leave`), Modifiers | Pointer input inside the instance. After `down`, moves and the `up` belong to the instance even outside it. |
| `wheel` | Instance, X, Y, Delta (120 per notch; positive = away from the user), Modifiers | The wheel over the instance. |
| `key` | Instance, Code (virtual-key), Flag (down), Modifiers | Only while the instance has focus. |
| `char` | Instance, Text | Typed characters (after keyboard layout and dead keys), only while it has focus. |
| `focus` | Instance, Flag | Gained or lost keyboard focus. |
| `drop` | Instance, X, Y, Paths, Modifiers | Files or folders dropped onto the instance (from the canvas or another plugin). |
| `frame` | Instance, Flag | Phase 39: Flag true = the user made the window frameless (nothing drawn around it). Also sent right after `attach` when it's on. |
| `linked` | Instance, State | Phase 15: data from the plugin that opened this instance with a link (`toLinked`). |
| `detach` | Instance | The instance is gone (closed, or its desktop unloaded). |
| `measured` | RequestId, Width, Height; Index | Reply to `measureText` (Width, Height) and `hitTestText` (Index, −1 = not on the text). |
| `textureLost` | ImageId | Phase 25: InfiniDesktop can't show those textures any more; share new ones. |
| `echoed` | RequestId, binary, Flag, Text | Answer to `echo`: the asked-for bytes in chunks of up to 256 KB, Flag on the last one. Text (and no data) if refused: speed tests have an allowance of 256 MB a minute per plugin, outside the normal read budget. |
| `shutdown` | | Exit now. The host kills the process after ~1 s. |

Modifiers: 1 Shift, 2 Ctrl, 4 Alt.

**Plugin → host**

| Type | Fields | Meaning |
|---|---|---|
| `hello` | Version, Name | First message. |
| `present` | Instance, Ops | The complete display list for the instance. It replaces the previous one. |
| `storeImage` | ImageId, Width, Height + binary | Premultiplied BGRA pixels, row stride 4·Width. Ids are chosen by the plugin and shared by all its instances. |
| `releaseImage` | ImageId | Frees an image. |
| `saveState` | Instance, State | Up to 64K characters, saved in the desktop's layout file and returned in `attach`. |
| `requestResize` | Instance, Width, Height | Asks for a new size. The host may clamp it, and answers with `resize`. |
| `requestFocus` | Instance | Asks for keyboard focus. |
| `setTitle` | Instance, Text | Phase 36: what the instance shows now (a file name, "page 3 of 12"; at most 200 characters, empty clears it). Shown after the plugin's name in its title bar and InfiniDesktop's window lists. Older hosts ignore it. SDK: `PluginInstance.SetTitle`. |
| `setFrameless` | Instance, Flag | Phase 39: makes one of its windows frameless (true) or framed. |
| `requestClose` | Instance | Phase 39: closes one of its windows, like its ✕ (it goes to the closed-recently list). |
| `openPlugin` | Instance, Name (a plugin id), State, Text (a link, or none) | Phase 15: opens another plugin next to the instance, with that saved state; only right after the user pressed on the instance. In State, `{address}` and `{computer}` become this plugin's computer. |
| `toLinked` | Text (the link), State | Phase 15: delivered as `linked` to the instances opened with that link. |
| `openFile` | Path | Opens a file or folder the way a double-click would. |
| `beginDrag` | Instance, Paths | While a button is down: start dragging these files out of the instance. Dropping on the canvas copies them there; dropping on another plugin sends it a `drop`. |
| `measureText` | RequestId, Text, FontSize, Bold, MaxWidth; Italic, Mono, Runs | How big the host will draw this text (MaxWidth 0 = one line). The answer is `measured`. |
| `hitTestText` | RequestId, Text, FontSize, Bold, Italic, Mono, Runs, MaxWidth, X, Y | Phase 22: which character of the text, laid out as drawn, is at (X, Y) from its top-left (links in a document). The answer is `measured`, with Index. |
| `showWindowLive` | Instance, Text (a window handle, decimal) | Phase 23: a live picture of that window of this computer, beside the instance. Local plugins only, right after a press on the instance. |
| `sharePicture` | ImageId, Width, Height, Text (mapping name) | Phase 25: a shared-memory picture (64-byte header: magic 0x50534449, version 1, width, height, stride, int64 sequence at 24, odd while writing; then premultiplied BGRA). Local plugins only. |
| `pictureChanged` | ImageId, X, Y, Width, Height | Phase 25: those pixels of a shared picture changed. |
| `shareTexture` | ImageId, Width, Height, Text ("handle0;handle1") | Phase 25: two shared D3D11 textures (B8G8R8A8, premultiplied, legacy shared flag). Local plugins only. |
| `texturePresented` | ImageId, Index | Phase 25: that texture (0 or 1) holds the newest frame. |
| `log` | Text | Written to the host's log. |
| `echo` | RequestId, Size, binary, Flag | Link speed test: the binary (up to 256 KB per message) is sent up; on the message with Flag the host answers with `echoed`, Size bytes in total. |

## Display list (`Ops`)
Each op has a `Kind` and `X, Y, W, H` in instance DIPs. Colors are `0xAARRGGBB`, as JSON numbers.

| Kind | Uses |
|---|---|
| 0 `FillRect` | Color |
| 1 `StrokeRect` | Color, Thickness |
| 2 `FillRoundRect` | Color, Radius |
| 3 `StrokeRoundRect` | Color, Radius, Thickness |
| 4 `Line` | from (X,Y) to (X+W, Y+H); Color, Thickness |
| 5 `Text` | Text, FontSize, Bold, Color, Align (0 leading, 1 center, 2 trailing), VAlign (0 top, 1 center, 2 bottom), Wrap. Without Wrap: one line, cut with "…". Segoe UI. Phase 22: Italic, Mono (Consolas) for the whole block, and Runs: styled spans `{Start, Length, Bold, Italic, Mono, Underline, Strike, Color, FontSize}` (Color/FontSize 0 = the block's). A host without them draws the block plainly. |
| 6 `Image` | ImageId, stretched into the rectangle; Opacity (0 = opaque) |

Everything is clipped to the instance's rectangle.

## Manifest (`plugin.json`)
Each plugin is a folder holding this file, placed in either:
- `%LOCALAPPDATA%\InfiniDesktop\plugins\<folder>\` (per user), or
- `<InfiniDesktop folder>\plugins\<folder>\` (bundled).

```json
{
  "id": "infinidesktop.imageviewer",
  "name": "Image viewer",
  "version": "1.0",
  "executable": "ImageViewer.exe",
  "icon": "icon.png",
  "defaultWidth": 360, "defaultHeight": 260,
  "fileTypes": [".png", ".jpg"],
  "processPerInstance": false,
  "keepAlive": false,
  "titleBar": true
}
```

- `executable` and `icon` are relative to the plugin's folder.
- **Python** (Phase 41): `executable` may be a `.py` or `.pyw` script. InfiniDesktop runs it with Python 3: the Python
  launcher (`pyw.exe`, installed by python.org's installer) if there is one, otherwise `pythonw.exe` or `python.exe`
  on PATH. Without Python, the plugin doesn't start (InfiniDesktop's log says why). Put the modules it imports, such as
  `infinidesktop_plugin.py`, in the same folder. No console window opens either way.
- `titleBar` (Phase 36): its windows get a permanent title bar (icon, name and title, minimize, maximize, close). Use it
  for app-like plugins (viewers); leave it out for widgets (a clock, a meter), whose frame shows on hover. The user can
  switch any window (right-click ▸ Title bar).
- `rightClick` (Phase 38): right-clicks inside the instance's content go to the plugin as `pointer` with Code 2 (a
  click: `down` and `up` together; a right-drag: `down`, moves, `up`). Without it, the right button never reaches a
  plugin and opens the window menu. With it, the window menu is still on the frame or title bar, and on Shift+right-click
  anywhere on the window. Use it for plugins that show something with its own context menu (a VM's screen).
- `allKeys` (Phase 39): while focused, every key goes to the plugin, Esc included (without it, Esc gives the keyboard
  back to the canvas). The user leaves it by clicking elsewhere. Alt+F4 stays Windows'.
- **Frameless windows** (Phase 39): the user can make any window frameless (Shift+right-click ▸ Frameless, or the
  control surface's Windows tab): nothing is drawn around it; Alt+drag moves it. The host sends `frame` (Instance,
  Flag = frameless) on change and right after attach when it's on, so a plugin can drop its own toolbars too. A plugin
  can switch one of its own windows with `setFrameless` (Instance, Flag), and close one with `requestClose` (Instance;
  like its ✕: it goes to the closed-recently list).
- The first time a plugin (or a changed executable) is about to run, InfiniDesktop asks the user to confirm. "Changed"
  covers every `.exe` and `.dll` in its folder, its `executable` whatever kind of file it is, and (Phase 41) Python code
  (`.py`, `.pyw`, `.pyd`): editing a Python plugin asks again.
- **Lifecycle:** a plugin process runs while one of its instances is visible (the current desktop or a portal), and
  stops 30 s after the last one goes away. With `keepAlive` it starts when one of its windows is first shown and then keeps running until InfiniDesktop exits.
- **Crashes:** InfiniDesktop restarts a crashed plugin automatically, up to 3 times in 2 minutes.
