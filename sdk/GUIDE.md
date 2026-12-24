# InfiniDesktop plugin author's guide

This guide explains how a plugin lives inside InfiniDesktop and which choices you have. It doesn't repeat the message
fields: those are in [docs/plugin-protocol.md](../docs/plugin-protocol.md). For the per-language API tables see
[cpp/README.md](cpp/README.md) and [python/README.md](python/README.md); for a first plugin, [README.md](README.md).

Names used below:

| | C# (`InfiniDesktop.PluginSdk`) | C++ (`InfiniDesktopPlugin.h`) | Python (`infinidesktop_plugin.py`) |
|---|---|---|---|
| The plugin | `PluginBase` | `idp::Plugin` | `idp.Plugin` |
| One window | `PluginInstance` | `idp::Instance` | `Instance` |
| A drawing op | `DrawOp` | `idp::DrawOp` | a dict from `idp.rect(...)` etc. |

Where the three SDKs differ, the text says so. "Not in the C++/Python SDK" means you can still send the message yourself
with `Send()` / `send()`, unless the text says the answer can't reach you.

---

## 1. How a plugin lives

### One process, many windows
- InfiniDesktop starts **one process per plugin** and sends it every window ("instance") of that plugin. Messages
  carry an `Instance` id to tell them apart.
- With `"processPerInstance": true` in `plugin.json`, each window gets its own process instead. The bundled VNC
  viewer does this (one network session per window). It costs a process per window.
- **Keep per-window data per window**: in `Tag` / `tag`, or in a dictionary keyed by the instance.
- **Instance ids are not stable.** The host makes a new id each time a window is loaded (a desktop opened again, a
  restart). The same saved window can even be loaded twice at once, with two ids. Never save an id; save what you need
  in the window's state (below).
- **Image ids belong to the process**, not to a window: every window of the plugin can draw the same picture.
- **Threads.** In all three SDKs your handlers run one at a time on the thread that called `Run()`. A second thread
  reads the pipe. Your own threads and timers must hand work back with `Post()` / `post()`. `MeasureText` waits for
  the host's answer and is safe inside a handler.
- **Timers.** C++ has `Every(ms, fn)` / `After(ms, fn)`; Python has `every(seconds, fn)` / `after(seconds, fn)`. Both
  run on the handler thread and skip ticks they fell behind on. The C# SDK has none: use `System.Threading.Timer` and
  `Post()` (the bundled plugins do).
- A handler that throws is logged ("handler failed", with a traceback in Python) and the plugin carries on.

### When InfiniDesktop starts and stops it
A window is **live** while its desktop is shown: the current desktop on any monitor, or a desktop shown inside a portal.
A live window needs a running process. The background preview of another desktop only shows each window's last frame;
it doesn't start anything.

| Event | What happens |
|---|---|
| A window becomes live | The process starts if it isn't running. Until your first frame the window shows your icon and "Starting NAME…". |
| Process start | Command line `--pipe <name>`; working folder = the plugin's folder; no console window. Connect within 15 s. |
| `hello` arrives | Its `Version` must be 1, or the host closes the connection. Its `Name` (up to 80 characters) replaces the manifest's name in the title bar and window lists. Then each live window gets `attach`. |
| Desktop left, window closed, portal closed | The window gets `detach`. |
| Last live window gone | The process is stopped **30 s** later (`shutdown`). Coming back within 30 s reuses it. |
| `"keepAlive": true` | The 30 s stop never happens. The process still starts only when one of its windows is first shown, then runs until InfiniDesktop exits. |
| `shutdown` | Exit now. The host kills the process about 1 s later. All three SDKs return from `Run()` on `shutdown` or when the pipe closes. |

### Crashes and restarts
- A **crash** is any end the host didn't ask for: the process exits, the pipe closes, or the host ends it for
  misbehaving. It kills a plugin that stops reading its pipe for 3 s, has 2000 messages waiting for it, or sends more
  than 5000 messages the host hasn't handled yet. It closes the connection of one that sends anything before `hello`,
  or a `hello` with the wrong version.
- **Automatic restarts:** up to 3 in 2 minutes while a window is live, each with a notice. After that the window shows
  "⟳ NAME stopped — click to restart". A plugin that crashed while none of its windows was shown simply starts fresh
  the next time one is.
- **After a restart** each window gets `attach` again with its last saved state. Its old display list stays on screen
  until you send a new one, but every picture is gone (stored images, shared pictures, textures): upload them again in
  `OnAttach`.

### The first-run question (trust)
Plugins aren't sandboxed: they run as the user. So before a plugin runs for the first time, InfiniDesktop asks
"Allow the plugin “NAME” to run?" with the executable's path. The default answer is No.
- The approval is tied to a **SHA-256 over the plugin's code**: every `.exe`, `.dll`, `.py`, `.pyw` and `.pyd` in its
  folder and subfolders, plus the `executable` whatever its type. It's computed again right before every start.
  **Any change asks again.** `plugin.json`, icons and data files don't count.
- A folder with more than 500 such files, or more than 512 MB of them, can't be verified, and the plugin doesn't run.
- A No lasts for the rest of the run. The window then says "NAME isn't allowed to run — click to choose again".
- Approvals are kept per user and listed in InfiniDesktop's settings, where they can be revoked.
- A plugin on another computer is approved there, by InfiniDesktop Agent (section 5).
- While you develop, every rebuild asks again. Use the harness (section 7) for quick rounds.

### Other desktops, visibility, saved state
**Visible** is not the same as live. A live window gets `visibility` false (`Visible` false) when:
- it's minimized;
- it's more than a screen's width away from what its view shows (so a window about to scroll in is already drawing);
- the monitor's canvas is at least 97% covered by another program's window, or InfiniDesktop's own window is minimized.

A window on a desktop that isn't shown isn't "invisible": it's detached. If a window isn't visible when it's attached,
`visibility` false follows right after `attach`. Pinned windows and windows in portals are visible while their view is.

**Saved state** is one string per window, up to 64K characters (UTF-16 units):
- `SaveState(text)` stores it in the desktop's layout file, in the desktop's folder. `attach` hands it back in `State`.
  The SDKs throw if it's too long; the host ignores an over-long one.
- It survives restarts, crashes and InfiniDesktop's own restarts. A closed window keeps it for the run (the Windows
  tab's "Closed recently" opens it again as it was).
- A desktop folder may be synced between computers, so the state travels with it. Keep passwords and machine-specific
  secrets out of it (the VNC viewer keeps its password in `%LOCALAPPDATA%` instead).
- No state yet: C# `null`, C++ `""`, Python `None`.
- Your plugin will meet states written by its older versions. Put a version number or a tolerant format in it.

---

## 2. Windows

### Title bar or hover frame
| | `"titleBar": true` | without it (the default) |
|---|---|---|
| At rest | A 28-DIP title bar **above** your content: icon, name, title text, pin, minimize, maximize, close. | Just your content. |
| On hover | The same, plus a resize grip. | A 22-DIP bar slides **over the top of your content**, with the name and buttons, and a 14-DIP resize grip covers the bottom-right corner. |
| Pointer moves | Over your content only. | Over the whole rectangle, the bar included, and `leave` when the pointer goes. Use it to show hover-only details exactly while the frame is shown (the Image viewer shows its caption then). |
| Suits | App-like plugins: viewers, lists. | Widgets: a clock, a meter. |

Your content keeps its size either way: the title bar grows upwards. Without a title bar, keep vital controls out of
the top 22 DIPs and the bottom-right corner. The user can switch any window (right-click ▸ Title bar).

### Frameless
- The user can make any window frameless (Shift+right-click ▸ Frameless, or the control panel's Windows tab). A
  plugin can do it for its own windows with `SetFrameless(true)`.
- Nothing is drawn around the content: no title bar, hover frame, grip, focus or selection outline. Alt+drag moves the
  window; Alt+drag in its bottom-right corner (up to 40 DIPs) resizes it. Without Alt, all input is yours.
- You're told with `frame` (`Frameless` changes, `OnFrame` / `on_frame` runs), also right after `attach` when it's on.
  Hide your own toolbars then if that suits the plugin.
- A frameless window has no ✕. If closing matters, offer it yourself: `Close()` / `close()` closes the window like its
  ✕ (it goes to "Closed recently").

### Pinned, minimized, maximized
The plugin isn't told about these states directly. It sees their effects:

| State | What the plugin sees |
|---|---|
| Pinned to the screen | Nothing new: the same messages. Pinned windows exist only on the current desktop, not in portals or the preview. |
| Minimized (an icon tile where it sat) | `visibility` false, and loss of focus. Its size is kept for when it comes back. |
| Maximized (fills the view, or its zone) | `resize`, and `resize` again when restored. |

### Size and `requestResize`
- Sizes are DIPs (1/96 inch) of the content. Content is 80 to 4000 DIPs per side; everything is clamped to that,
  `defaultWidth`/`defaultHeight` included (320×220 when left out).
- **Draw again on every `resize`.** The host doesn't stretch your old display list to the new size.
- `Scale` is the monitor's device pixels per DIP. `resize` also comes when it changes.
- `RequestResize(w, h)` asks for a new content size. The host clamps it, resizes the window, saves the layout and
  answers with `resize`. Use it sparingly: the user's own resizing should win. The VNC viewer uses it to fit the remote
  screen once.

### Keyboard focus, `allKeys`, Esc
- A press on a window's content gives it the keyboard (`focus` true). A press on its bar does too. A press anywhere
  else on the canvas takes it away. The active window's title bar turns blue.
- **Esc** gives the keyboard back to the canvas, and the plugin never sees it, unless the manifest says `"allKeys":
  true`. Then every key goes to the plugin, Esc included, and the user leaves by clicking elsewhere. Use it for
  plugins that front another system (a VM, a remote screen). **Alt+F4** always stays Windows'.
- `key` carries virtual-key codes, down and up, with Shift/Ctrl/Alt. `char` carries typed text after the keyboard
  layout and dead keys, printable characters only: handle Enter, Backspace and Tab with `key`.
- `RequestFocus()` is honoured only within 2 s after the user pressed on that window. A plugin can't take the keyboard
  on its own.
- When you lose focus, let go of anything you treat as held down (the VNC viewer releases keys held on the remote side).

### Pointer, wheel, right button
- `pointer` `down` and `up` come with button 1 (left). After a `down`, the moves and the `up` belong to the window even
  outside it. Moves always carry button 0: between a `down` and its `up` they're a drag, otherwise hover. There's no
  double-click message: time two `down`s yourself (the Image viewer uses 500 ms).
- When a plugin falls behind, the host drops pointer moves first.
- The wheel over your content goes to you (120 per notch; positive = away from the user), also inside portals.
- **Right button:** without `"rightClick": true` the plugin never sees it, and a right-click opens the window menu.
  With it, a right-click in the content arrives as `down` and `up` with button 2 together; a right-drag as `down`,
  moves and `up`. The window menu stays on the frame, the title bar and Shift+right-click.

### The title text
`SetTitle(text)` says what the window shows now: a file name, "page 3 of 12". It's shown as "NAME — title" in the
title bar, the Windows tab and the taskbar's tip, and saved with the window. At most 200 characters; control characters
are removed; empty clears it. Send it when it changes, not with every frame.

### Files: `fileTypes`, opening, drops
- `"fileTypes": [".png", ".jpg"]` lists extensions (with the dot, any case). `"*"` means any file. Folders never match.
  A matching file's right-click menu then offers **Show on canvas with NAME** (only the first 16 installed plugins
  are checked).
- **There's no separate "open" message.** A window opened for a file gets the file as a `drop` at the centre of the
  window, right after `attach`. The same happens when files are dropped on a launcher icon (section 2, launchers),
  whatever `fileTypes` says. Handle opening in `OnDrop`, and check the file type yourself.
- **Drops:** icons dragged from the canvas onto a window, or files dragged out of another plugin, arrive as `drop` with
  the paths and the point. A drop on a minimized window only restores it; the files aren't delivered.
- **Dragging files out:** call `BeginDrag(paths)` while the user's button is down on your window (on a `down` or
  `move`). The host takes over: your press ends with an `up`, and it carries the drag. Only paths that exist count. The
  drop must move more than 8 pixels and end outside your window, or nothing happens. On the canvas, a folder icon or a
  portal it copies (Shift moves); on another plugin it becomes that plugin's `drop`.
- `OpenFile(path)` opens a file or folder as a double-click would. The path must exist.

### Links between plugins
One plugin can open another next to itself and keep it updated. The Window list does this: a click on a window of
another computer opens a VNC view of just that window, and moves the view when the window moves.

| | C# | C++ | Python |
|---|---|---|---|
| Open another plugin | `inst.OpenPlugin(pluginId, state, link)` | `Send()` an `openPlugin` | `send("openPlugin", …)` |
| Send updates to it | `SendToLinked(link, data)` | `Send()` a `toLinked` | `send("toLinked", …)` |
| Receive updates | `OnLinked(inst, data)` | `OnMessage` (Type `linked`, `State`) | `on_message` (same) |

```python
self.send("openPlugin", Instance=w.id, Name="yourname.viewer", State=state, Text=link)
self.send("toLinked", Text=link, State=data)
```

The rules, from the host:
- `openPlugin` works only within 3 s after a press on the asking window, and only from a window on a desktop (not in a
  portal, not pinned). The plugin it opens must be installed on InfiniDesktop's own computer.
- The new window opens to the right of the asking one, tops aligned, with `state` as its saved state.
- In `state`, `{address}` and `{computer}` become the asking plugin's computer as InfiniDesktop reaches it
  (`127.0.0.1` and this computer's name for a local plugin). That's how a plugin on another computer hands its address
  to a viewer running here.
- `link` is your own id. There's one window per link: asking again brings the open one to the front. The link is saved
  with the opened window, so updates still reach it after restarts.
- `toLinked` goes to every attached window opened with that link, as `linked`. Its data is limited to 64K characters.
- C# also has `ShowWindowLive(hwnd)`: a live picture of one of this computer's windows beside yours. Local plugins
  only, right after a press. Not in the C++/Python SDK.

### Launcher icons and the taskbar
Every installed plugin can be launched without the canvas menu; there's nothing to declare.
- **Launcher icons** on the canvas (Add ▸ Launcher icon, or a window's right-click menu) and **taskbar pins** show the
  plugin's icon and name. They name the plugin by its `id` (or `COMPUTER/id` for another computer's plugin).
- Double-click or click: no window of it on this desktop yet → a new one; one → it's shown; several → a menu to choose.
- Files dropped on a launcher icon open a new window and arrive as its first `drop`.
- So: **keep your `id` stable.** Saved windows, launcher icons and taskbar pins all find your plugin by it.

---

## 3. Three ways to show content on the canvas

Every window shows a display list. Pictures and GPU textures are ways to fill an `Image` op in that list with pixels
you make yourself. You can mix them in one window: the GPU demo draws a label from the display list over its texture.

### 3.1 The display list
You send the **whole list** of shapes and text for a window with `Present`. It replaces the previous one. The host
keeps it and draws it itself wherever the window appears: on the canvas, in portals, in the background preview, during
transitions, and on the control panel's map (rebuilt at most once a second). You send nothing while the user pans.

What's in it:
- **Shapes:** filled and outlined rectangles, rounded rectangles, lines.
- **Text** in Segoe UI (Consolas with `Mono`). One line cut with "…", or wrapped. `Align` and `VAlign` place it in its
  rectangle.
- **Styled text** (`Runs`): bold, italic, mono, underline, strike, colour and size per span. Positions count UTF-16
  units. C#: `DrawOp.RichText` and `TextRun`; C++: `DrawOp::Runs`; Python: `label(..., runs=[text_run(...)])`.
- **Pictures:** `Image` ops, from any of the kinds below.
- Colours are `0xAARRGGBB`: `0x3366CC` without `0xFF` in front is fully transparent.
- Everything is clipped to the window.

**Measuring and hit testing.** The host lays text out, so ask it how big text will be:

| | C# | C++ | Python |
|---|---|---|---|
| `measureText`, plain | `MeasureText(text, size, bold, maxWidth)` | `MeasureText(...)` | `measure_text(...)` |
| `measureText` with runs, italic, mono | `MeasureText(text, runs, size, maxWidth, …)` | no | no |
| `hitTestText` (the character at a point, e.g. a link) | `HitTestText(...)` | no | no |

Each call waits up to 2 s and returns (0, 0) or −1 without an answer. In C++ and Python, sending `hitTestText` or a
styled `measureText` yourself doesn't help: the SDK's reader drops a `measured` answer it didn't ask for. Use C# for
documents with clickable text (the Document viewer does).

**Limits** (the host enforces them): 20,000 ops per list (a longer list is ignored), 20,000 characters per text op,
font sizes up to 200, 2,000 runs per op, coordinates within ±1,000,000. An op with NaN or infinity is dropped; the
rest of the list still draws. One message's JSON is at most 4 MB.

**Cost.** Each `present` is decoded and drawn by InfiniDesktop. Static content costs nothing after the first frame.
In the measurements below the display list was the cheapest kind for the plugin itself.

```csharp
protected override void OnAttach(PluginInstance w) => Draw(w);
protected override void OnResize(PluginInstance w) => Draw(w);

private void Draw(PluginInstance w)
{
    float width = (float)w.Width, height = (float)w.Height;
    w.Present(new List<DrawOp>
    {
        DrawOp.RoundRect(0, 0, width, height, 8, 0xFF1C212A),
        DrawOp.Label("42 items", 12, 0, width - 24, 32, 14, 0xFFE6E9EF, bold: true),
    });
}
```

**Choose it** for anything made of text and shapes: widgets, lists, forms, meters, documents. It's sharp at any size,
works on other computers, shows on the map, and costs the least.

### 3.2 Pictures
#### Stored images
`StoreImage(width, height, bgra)` uploads pixels and returns an id; draw it with `Picture(id, x, y, w, h)`.
- **Format:** premultiplied BGRA, 4·width bytes a row, no padding. (GDI+'s `Format32bppPArgb` is that.)
- **Sharpness:** a picture is stretched into its rectangle. Upload it at `Width·Scale` by `Height·Scale` pixels for a
  sharp result (the Image viewer does, and re-uploads on `resize`).
- **Changing it:** `ReplaceImage(id, …)` sends new pixels under the same id; display lists using it update without a
  new `present`. All three SDKs have it.
- **Freeing it:** `ReleaseImage(id)`. All of a plugin's pictures go when its process stops or crashes.
- **Limits:** 16,384 pixels per side, and 64 MB of pixels per message, so about 4096×4096 at most in one piece. A
  process can keep 256 MB of stored images; past that, new ones are dropped (with a log line).
- **Cost:** every update sends every pixel through the pipe and is copied by the host. A plugin on this computer has a
  separate allowance of 48 MB a second for `storeImage`; on another computer pictures share the general 2 MB a second.

```python
image_id = self.store_image(64, 64, bytes(bgra))      # premultiplied B, G, R, A per pixel
w.present([idp.picture(image_id, 0, 0, w.width, w.height)])
```

**Choose it** for icons, thumbnails and photos that change now and then. In Python, building pixels by hand is slow;
the Counter example's 64×64 picture is about the largest worth making that way.

#### Shared-memory pictures (C# and C++)
For big or fast-changing pictures (a remote screen, PDF pages, an animation), the pixels needn't travel at all.
`CreateSharedPicture(width, height)` makes a picture in memory InfiniDesktop reads directly. You write into it and
say which rectangle changed; only that message goes through the pipe. Draw it with `Picture(picture.Id, …)`, like a
stored image.

How it works, and the rule that matters:
- The memory is a named file mapping (`Local\InfiniDesktop.Picture.…`) with a 64-byte header and then the pixels,
  premultiplied BGRA, stride exactly width·4. The host maps it read-only, up to 1 GB per plugin process.
- **The "being written" rule.** The header's sequence number is odd while you write and even when you're done. The
  host doesn't copy a picture that's odd, or whose number changed during the copy; it tries again on the next frame.
  So **write briefly.** A picture that's being written most of the time hardly ever updates. (The first C++ Plasma
  example computed each pixel straight into the shared memory, was "being written" 89% of the time, and only updated
  when clicked.) Draw a frame in your own buffer, then copy it in.
- The host copies only the changed rectangle to the graphics card. If many small parts change (tiles), write them all
  and announce **one** rectangle around them per redraw: one message per tile would run into the 300-messages-a-second
  budget (the VNC viewer does this).
- Same size again: write into the same picture (the Document viewer rewrites a page in place). New size: dispose the
  old picture and make a new one, with a new id, and `present` a list using it.

| | C# `SharedPicture` | C++ `idp::SharedPicture` |
|---|---|---|
| Whole picture from your buffer | `Write(bgra)` | `Write(bgra)` |
| A rectangle from your buffer | `Write(x, y, w, h, bgra)` | no: use `BeginWrite`/`EndWrite` |
| Write in place | `BeginWrite()` → `IntPtr`, then `EndWrite(x, y, w, h)` | `BeginWrite()` → `uint8_t*`, then `EndWrite(x, y, w, h)` |
| On another computer | `BeginWrite()` returns `IntPtr.Zero`: use `Write` | `BeginWrite()` returns a local buffer; `EndWrite()` sends it |
| Free it | `Dispose()` | destroy the `unique_ptr` |

```cpp
// Once per size:
auto picture = CreateSharedPicture(pw, ph);
w.Present({ idp::Picture(picture->Id, 0, 0, w.Width, w.Height) });  // the list doesn't change per frame
// Each frame:
DrawFrame(buffer);              // your own memory
picture->Write(buffer.data());  // "being written" only during the copy
```

**The remote fallback.** On another computer (section 5) there's no shared memory. The same calls then send the
**whole** picture as a stored image under the same id, even when only a small rectangle changed (`IsShared` is false).
Your code needn't change, but a big, fast picture becomes expensive over a network.

Python has no shared pictures.

**Choose it** for large pictures that change often, drawn on the CPU or read from somewhere (a decoder, a network).

### 3.3 GPU textures (C# only, this computer only)
A plugin that renders with Direct3D 11 can hand InfiniDesktop the textures themselves. Nothing is copied.
- Make **two** textures: `B8G8R8A8_UNorm`, premultiplied, with the legacy shared flag (`D3D11_RESOURCE_MISC_SHARED`),
  up to 16,384 per side. Share them with `ShareTexture(width, height, handle0, handle1)`, the handles from
  `IDXGIResource.GetSharedHandle`. It returns the id for `Picture`.
- Each frame: render into one, **flush** the device context, then `PresentTexture(id, index)`. InfiniDesktop shows that
  one while you draw into the other.
- Put `Picture(id, …)` in the display list once. Frames then arrive by `PresentTexture` alone; send a new list only
  when the layout around it changes.
- **Losing them:** if InfiniDesktop can't open the textures any more (a graphics reset), it sends `textureLost` once;
  `OnTextureLost(id)` should share new ones (a new id). If your own device is lost, make the device and everything
  again. On `resize`, make new textures at the new size. The GPU demo does all three.
- **Freeing them:** `ReleaseImage(id)` for the old pair, on a resize and on `detach`. InfiniDesktop has them open too,
  and holds their video memory until you say so or your process ends.
- **Local only:** on another computer `ShareTexture` throws, and the host ignores textures from remote plugins anyway.
  Check `IsLocal` first and fall back to a display list or a picture.
- The control panel's map can't show a texture: it shows stored and shared pictures only.
- C++: not in the header. The messages are plain (`shareTexture`, `texturePresented`; `textureLost` arrives in
  `OnMessage`), so `Send()` works if you bring your own Direct3D code. Python: no.

```csharp
int id = ShareTexture(pw, ph, handle0, handle1);
w.Present(new List<DrawOp> { DrawOp.Picture(id, 0, 0, (float)w.Width, (float)w.Height) });
// each frame:
Render(textures[back]); context.Flush(); PresentTexture(id, back); back = 1 - back;

protected override void OnTextureLost(int id) { /* make new textures, share them, present the new id */ }
```

**Choose it** for content you already render on the GPU: 3D, video, heavy animation.

### Measured: what the three kinds cost
These numbers were **measured** with DualTest
(section 4): a 480×320 test card animating at about 30 frames a second, on one PC with a 4K monitor at 29 Hz. Read
them as proportions, not promises.

| Animating | Display list | Shared memory | GPU texture |
|---|---|---|---|
| Press → screen, median | 102 ms | 104 ms | 103 ms |
| CPU, % of a core: plugin / InfiniDesktop / Windows' compositor | 7 / 26 / 9 | 20 / 35 / 12 | 9 / 23 / 10 |
| GPU %: plugin / InfiniDesktop / compositor | – / 38 / 27 | 9 / 31 / 27 | 3 / 34 / 31 |
| Plugin memory | 30 MB | 55 MB | 53 MB |

What they say:
- **The delay is the same for all three.** Almost all of it is InfiniDesktop's own path to the screen, not the delivery.
- **An animating plugin costs InfiniDesktop more than it costs the plugin.**
- **Shared memory cost the most** here, because DualTest drew on the GPU and read every frame back (a 1.2 MB copy per
  frame). A picture drawn on the CPU skips the read-back.
- **Still** (nothing animating), every mode was near zero; InfiniDesktop used 0.5–1.3%.
- Later work halved InfiniDesktop's GPU use while a plugin animates (about 5% instead of 12%) and measured the
  display-list delay at 71–79 ms on a 30 Hz monitor. On a 60 Hz monitor the delay roughly halves.

### Comparison
| | Display list | Stored image | Shared picture | GPU texture |
|---|---|---|---|---|
| Who makes the pixels | InfiniDesktop | you, on the CPU | you, any way | you, with Direct3D 11 |
| What goes through the pipe per change | the whole list | every pixel | "this rectangle changed" | "texture N is ready" |
| Text sharp at any size | yes | stretched | stretched | stretched |
| On the control panel's map | yes | yes | yes | no |
| On another computer | yes | yes | yes, as whole stored images | no |
| C# | yes | yes | yes | yes |
| C++ | yes (plain `MeasureText` only) | yes | yes | `Send()` only |
| Python | yes (plain `measure_text` only) | yes (small pictures) | no | no |
| Limits | 20,000 ops, 4 MB a message | 16,384 a side, 64 MB a message, 256 MB per process | 16,384 a side, 1 GB per process | 16,384 a side |
| Best for | widgets, lists, documents | icons, thumbnails, photos | remote screens, PDF pages, CPU animation | 3D, video, GPU animation |

---

## 4. Dual mode: one program, plugin or standalone

A program can be a plugin when InfiniDesktop starts it (with `--pipe <name>`) and an ordinary windowed app when the
user starts it. DualTest (`plugins/DualTest` in the source tree, a test tool) does this to compare the two.

### How DualTest does it
- `Main` looks for `--pipe` in its arguments. Found: `new DualTestPlugin().Run(args)`. Not found: `new
  WindowMode().Run()`, a plain Win32 window with a flip-model swap chain.
- **One description of the picture.** `TestCard.Build(width, height, …)` returns the card as a `List<DrawOp>` in DIPs.
  - Plugin, display-list mode: that list goes to `Present` as it is.
  - Plugin, picture or texture mode, and its own window: `OpRenderer` draws the same list with Direct2D, the way
    InfiniDesktop does (same shapes, Segoe UI, alignment, "…" trimming), into a texture or the swap chain.
- **One input model.** `TestCard.HitTest(x, y, width, …)` returns what was hit ("press", "picture", "animation"). The
  plugin calls it from `OnPointer`; the window calls it from `WM_LBUTTONDOWN` and `WM_POINTERDOWN`, after dividing
  pixels by its scale.
- **The same timing.** Both modes draw on a 15 ms timer and answer a press at once. (15, not 16: Windows' timer ticks
  every 15.6 ms, so 16 means every other tick.)
- Window mode makes itself per-monitor DPI aware and takes its scale from `GetDpiForWindow`, so DIPs mean the same in
  both modes.

### Structuring your code
Keep three layers:
1. **The model:** your data and state, no drawing and no I/O.
2. **The picture:** a function from (model, width, height in DIPs) to a list of ops. Pure, so both modes call it.
3. **Two front ends:** the plugin (`Present` the list, map `OnPointer`/`OnKey` to model calls) and the window (render
   the list yourself, map window messages to the same calls).

Things that differ per mode belong in the front ends: saving state (`SaveState` on the canvas, your own file in a
window), `Visible`, files dropped, the title (`SetTitle` vs the window caption).

```csharp
internal static class Program
{
    [STAThread]
    private static int Main(string[] args) =>
        Array.IndexOf(args, "--pipe") >= 0 ? new CardPlugin().Run(args) : new CardWindow().Run();
}

internal sealed class Card                       // model + picture: shared by both modes
{
    public bool On;
    public bool Press(double x, double y) { if (x > 140 || y > 140) return false; On = !On; return true; }
    public List<DrawOp> Build(double w, double h) => new List<DrawOp>
    {
        DrawOp.Rect(0, 0, (float)w, (float)h, 0xFF15181E),
        DrawOp.Rect(16, 16, 124, 124, On ? 0xFF00FFFF : 0xFFFF00FF),
    };
}

internal sealed class CardPlugin : PluginBase    // front end 1
{
    public override string Name => "Card";
    private static Card C(PluginInstance i) => (Card)(i.Tag ?? (i.Tag = new Card()));
    protected override void OnAttach(PluginInstance i) => Draw(i);
    protected override void OnResize(PluginInstance i) => Draw(i);
    protected override void OnPointer(PluginInstance i, PointerArgs e)
    {
        if (e.Kind == "down" && e.Button == 1 && C(i).Press(e.X, e.Y)) Draw(i);
    }
    private static void Draw(PluginInstance i) => i.Present(C(i).Build(i.Width, i.Height));
}
// Front end 2, CardWindow: a window that draws Card.Build(...) with a DrawOp renderer (DualTest's OpRenderer).
```

### In C++ and Python
Check the arguments **before** calling `Run()`: without `--pipe`, the SDKs' `Run()` prints "… is an InfiniDesktop
plugin" to stderr and returns 2.

```cpp
int main(int argc, char** argv)
{
    for (int i = 1; i < argc; i++) if (strcmp(argv[i], "--pipe") == 0) return CardPlugin().Run(argc, argv);
    return RunOwnWindow();  // your Win32 window, drawing the same ops
}
```

```python
if __name__ == "__main__":
    sys.exit(CardPlugin().run() if "--pipe" in sys.argv[1:] else run_own_window())
```

Neither SDK draws a display list for you outside InfiniDesktop: the window side needs its own renderer for the ops you
use (Direct2D in C++; any GUI toolkit in Python). InfiniDesktop starts Python plugins with `pythonw.exe`/`pyw.exe`
when it can, so a script started that way has no console.

### The trade-offs (measured)
| Same card, same monitor (4K, 29 Hz) | Own window | On the canvas (any kind) |
|---|---|---|
| Press → screen, median | **4.9 ms** | **102–104 ms** |
| Block moves a second (animating) | 54 | 28.6–29.5 |
| Unevenness of the motion | 5.2 ms | 8.7–17.2 ms |
| Compositor GPU while animating | 3% | 27–31% |
| InfiniDesktop CPU while animating | – | 23–35% of a core |

- On the canvas a press took about 100 ms to show; in its own window about 5 ms. The rest is InfiniDesktop's way to the
  screen (frames waiting in its swap chain, and Windows composing the canvas). Later measurements: 71–79 ms at 30 Hz
  after its changes; at 60 Hz it roughly halves.
- An animating window on the canvas costs InfiniDesktop and the compositor far more than its own window would.
- Still windows cost next to nothing either way.
- What the canvas gives in return: the window lives on the desktop with its files, pans and saves with it, shows in
  portals and on the map, has its text drawn sharp by the host, and needs no window of its own.

So: games, video and anything where a click must feel instant belong in their own window; dashboards, viewers and
widgets are at home on the canvas. Dual mode lets the user pick.

---

## 5. Plugins on other computers

### Through InfiniDesktop Agent
InfiniDesktop Agent is a small tray program for another computer. It connects to InfiniDesktop over TCP (port 47800
by default), offers the plugins installed beside it, and when a window of one becomes live it starts the plugin
**exactly as InfiniDesktop does**: `--pipe <name>`, the same protocol, a local pipe. It relays the frames. Any plugin
works there unchanged, Python ones too.
- The agent finds plugins in InfiniDesktop's `plugins` folder beside it, its own `plugins` folder, and
  `%LOCALAPPDATA%\InfiniDesktop Agent\plugins\`.
- The first-run question is asked on that computer, by the agent.
- They appear in InfiniDesktop's Add menu as "NAME (on COMPUTER)" while the agent is connected. When it's away, the
  window shows its last picture dimmed with "Waiting for COMPUTER…" and comes back by itself.
- When the connection ends, the agent sends `shutdown` and stops the plugin a second later.

### What the plugin sees
- The environment variable **`INFINIDESKTOP_LINK`**: the address the agent reached InfiniDesktop at (e.g. a VPN
  address). It isn't set for local plugins. The SDKs test it: `PluginBase.IsLocal`, `Plugin::IsLocal()`,
  `Plugin.is_local()`.
- Everything else is the same messages. The Network speed plugin uses the address to name the route it measures.

### What doesn't work remotely
| Feature | On another computer |
|---|---|
| Shared pictures | Fall back to whole stored images through the connection (section 3.2). |
| GPU textures | `ShareTexture` throws; the host ignores them. |
| Files | No drops, no "Show on canvas with", no `fileTypes`; `openFile` and `beginDrag` are ignored. |
| `showWindowLive` | Ignored. |
| The icon | Sent only if it's a PNG of about 72 KB or less (96K base64 characters). |
| stderr | Not logged anywhere. Use `Log()`. |
| Picture speed | The 48 MB/s picture allowance is for local plugins; remote pictures share the 2 MB/s budget. |

What works: pointer, keys, wheel, the manifest's `titleBar`, `rightClick` and `allKeys`, resizing, saved state, titles, `log`, `measureText`, `openPlugin` (it opens a plugin
installed on InfiniDesktop's computer, with `{address}`/`{computer}` filled in with the plugin's computer) and
`toLinked`. A remote plugin's stuck-write limit is 30 s instead of 3 s, since networks stall.

### Measuring the link (C# only)
`Echo(upBytes, downBytes)` sends bytes up and asks for bytes back, and returns the seconds it took (null if refused or
timed out). It blocks: call it from your own thread, never a handler. Up to 64 MB per request, sent in 256 KB chunks;
each plugin process may echo 256 MB a minute (`LastEchoRefusal` says why one was refused). The Network speed plugin is
the example. Not in the C++/Python SDK.

### Agent file transfers
The C# SDK assembly contains `FileTransfer` (`AgentFiles.cs`), but that's the protocol between the agent and
InfiniDesktop for copying files between computers. A plugin has no message to start or receive a transfer.

---

## 6. Performance rules

1. **Present only when the picture changes.** InfiniDesktop keeps your last list and redraws it for panning, portals
   and the map. If you send several frames faster than it handles them, it uses only the newest anyway.
2. **Stop when not `Visible`.** Skip invisible windows in your timer tick, and redraw at once when `visibility` comes
   back true (the Clock examples do both). Better still, pause the source (the VNC viewer stops asking for updates).
3. **One timer for all windows.** Start it on the first `attach`, stop it when the last window detaches (`Instances`
   / `instances` still holds that window during `OnDetach`, so check for 1 in C++ and Python; the C# SDK has already
   removed it).
4. **Use 15 ms, not 16, for about 60 frames a second** (Windows' timer ticks every 15.6 ms).
5. **Size pictures to what's shown:** `Width·Scale` pixels, capped (the Image viewer caps at 4096; Plasma at 400 wide,
   stretched). Release what's off screen (the Document viewer keeps pages ±1 around the visible ones).
6. **Announce one changed rectangle per redraw,** not one per tile.
7. **Keep handlers short.** Do slow work (file decoding, rendering PDFs, network) on your own thread and `Post` the
   result. The SDKs keep reading the pipe meanwhile, but your frames wait.

The host's budgets, per plugin process:

| Budget | Limit | Past it |
|---|---|---|
| Messages read | 300 a second and 2 MB a second | The host stops reading until the next second; your writes block. |
| `storeImage` from a local plugin | 48 MB a second, outside the budget above | Same. |
| Messages waiting to be handled by the host | 5,000 | Killed (counts as a crash). |
| Messages waiting for the plugin | 2,000 | Killed. Pointer moves are dropped first, above 200 waiting. |
| A write the plugin doesn't read | 3 s (30 s remote) | Killed. |
| Message size | 4 MB JSON, 64 MB binary | The SDKs throw. |
| Stored images | 256 MB | New images dropped. |
| Shared pictures mapped | 1 GB | New pictures not shown. |
| Display list | 20,000 ops | The list is ignored. |
| `log` | 20 lines per 10 s, 500 characters each | Ignored for a while. |
| stderr | the first 200 lines per run | Not logged. |
| `echo` | 256 MB a minute | Refused. |

Every animating window costs InfiniDesktop a share of a core and of the GPU (section 3). Animate only what the user is
looking at.

---

## 7. Testing and debugging

### PluginHarness
`PluginHarness.exe` (in the SDK download's `PluginHarness` folder; `tools/PluginHarness` in the source) is a stand-in InfiniDesktop.

```
PluginHarness <plugin folder> [more folders] [--trace] [--watch SECONDS]
```

- It reads `plugin.json` with InfiniDesktop's own manifest reader and starts the plugin the same way (`--pipe`, Python
  scripts through Python).
- It plays a session with two windows: attach, resize, pointer (with a drag outside the window), wheel, keys,
  characters (an emoji too), focus, frame, visibility, an unknown message type, a second window with saved state, a
  file and a folder drop, detach and shutdown. It answers `measureText`, `hitTestText` and `requestResize`.
- It checks every message:
  - **errors** for what InfiniDesktop would refuse: no `hello` or the wrong version, unreadable JSON, pictures of the
    wrong size or byte count, a shared picture with a bad name or header, no first frame within 3 s, no exit after
    `shutdown`;
  - **warnings** for likely mistakes: invisible colours, no redraw after a resize, messages for closed windows, a shared
    picture "being written" more than half the time, a slow exit.
- It prints the plugin's stdout and stderr (Python tracebacks).
- `--trace` prints every message both ways. `--watch 5` keeps the first window open 5 s, to see a timer at work.
- Exit code 0: passed (warnings allowed); 1: errors; 2: no folder given.
- It doesn't ask the first-run question, so it's the quick loop while you rebuild.

The harness checks shared pictures the way InfiniDesktop does: the header's stride must be exactly width·4 (the SDKs
always write that).

### In InfiniDesktop
- **The log** is `InfiniDesktop.log` next to `InfiniDesktop.exe` (or `%LOCALAPPDATA%\InfiniDesktop\logs\` when that
  folder can't be written); the run before is kept as `InfiniDesktop.log.1`. The agent logs to `InfiniDesktop.Agent.log`
  next to its exe. Lines about your plugin contain "Plugin NAME:".
- It records starts (with the pid), `hello`, the first-run answer, crashes and exit codes, kills and why, "sending too
  fast", bad images and pictures, oversized lists, and your `Log()` lines.
- **stderr** of a local plugin goes to the log as "Plugin NAME (stderr): …", the first 200 lines per run, 500
  characters each. It's how a Python script that fails before connecting, or a C++ `fprintf(stderr, …)`, gets seen.
  Plugins on other computers: not logged.
- **Restart a plugin by hand:** its window's right-click menu ▸ Restart plugin (shown once it crashed or was declined),
  or click its "stopped" panel.

### `INFINI_TRUST_ALL_PLUGINS`
With `INFINI_TRUST_ALL_PLUGINS=1` in InfiniDesktop's environment, every plugin runs without the first-run question.
Nothing is saved as approved, and the log says "TEST SWITCH" at start. **It's for automated tests**, not for users or
everyday development: it switches off the only check that stands between a changed executable and your account. The
agent has its own switch for its tests.

---

## 8. Shipping a plugin

### The folder
```
MyPlugin\
  plugin.json
  MyPlugin.exe                   C#: with InfiniDesktop.PluginSdk.dll (and other DLLs) beside it
  icon.png
```
- **C#:** .NET Framework 4.8; the SDK is `InfiniDesktop.PluginSdk.dll`. Ship every DLL your exe loads.
- **C++:** link the runtime statically (MinGW `-static`), or ship its DLLs. A console program is fine: InfiniDesktop
  starts plugins without a console window.
- **Python:** the script, a copy of `infinidesktop_plugin.py`, and any other modules your script imports (or have them
  installed in the user's Python). Python 3.8 or newer: InfiniDesktop uses the Python launcher (`pyw.exe -3`) if
  there is one, otherwise `pythonw.exe` or `python.exe` on PATH. Without Python the plugin doesn't start, and the log
  says why.

### The manifest
| Field | Required | Notes from the code |
|---|---|---|
| `id` | yes | Unique and stable: saved windows, launcher icons and taskbar pins find the plugin by it. A per-user plugin with the same id as a bundled one wins. |
| `executable` | yes | Relative to the folder, inside it (no absolute path, no `..`). `.exe`, or `.py`/`.pyw`. |
| `name` | no | Defaults to the id. Once running, the name in your `hello` is shown instead. |
| `version` | no | Informational: InfiniDesktop doesn't read it (it passes it on for remote plugins). |
| `icon` | no | Relative to the folder. Read at up to 96 pixels. A PNG works everywhere, remote too. |
| `defaultWidth`, `defaultHeight` | no | Content size in DIPs; 320×220 if left out; 80 to 4000. |
| `fileTypes` | no | Extensions with the dot, or `"*"` (section 2). |
| `processPerInstance` | no | A process per window. |
| `keepAlive` | no | Never stopped once started (section 1). |
| `titleBar` | no | A permanent title bar (section 2). |
| `rightClick` | no | Right-clicks in the content go to the plugin. |
| `allKeys` | no | Esc goes to the plugin too. |

A manifest without `id` or `executable`, or whose executable is missing, is skipped with a line in the log.

### Versions
- **The protocol version is 1**, and `hello` must say exactly 1: InfiniDesktop closes any other connection. Don't
  change it.
- New features arrive inside version 1 as new messages and fields. Hosts ignore fields and messages they don't know,
  so a newer plugin still runs on an older InfiniDesktop (its `setTitle`, say, is ignored there).
- The other way round: C++ and Python pass messages they don't know to `OnMessage` / `on_message`. The C# SDK
  silently drops them; a newer message needs a newer SDK.
- Your own version is yours to track. Updating the plugin changes its files, so **users are asked again** whether to
  run it. Keep reading the state strings your older versions saved.

### The icon
`icon.png` shows on the stand-in before your first frame, in the title bar, on a minimized window's tile, in the
Windows tab, on launcher icons and the taskbar. Make it square and at least 96 pixels. Without one those places have
no picture.

### Where users put it
- **Per user:** `%LOCALAPPDATA%\InfiniDesktop\plugins\<folder>\`.
- **Bundled:** `<InfiniDesktop folder>\plugins\<folder>\`.
- **On another computer:** the agent's folders (section 5).

The folders are scanned again each time the canvas menu's Add list opens: no restart is needed. The user then picks
Add ▸ your plugin and answers the first-run question once.

Before you ship, run the harness on the finished folder: it starts the plugin from that folder exactly as
InfiniDesktop will.
