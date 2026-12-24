# InfiniDesktop plugins in Python

One module, [infinidesktop_plugin.py](infinidesktop_plugin.py): Python 3.8 or newer, standard library only. It does the
pipe, the messages and the threads; you write the handlers. See [../README.md](../README.md) for what a plugin is and
how to try one.

```python
import sys
import infinidesktop_plugin as idp

class Hello(idp.Plugin):
    name = "Hello"

    def on_attach(self, w):
        self.draw(w)

    def on_resize(self, w):
        self.draw(w)

    def draw(self, w):
        w.present([
            idp.round_rect(0, 0, w.width, w.height, 10, 0xFF202833),
            idp.label("Hello", 0, 0, w.width, w.height, 24, 0xFFFFFFFF, bold=True, align=idp.CENTER),
        ])

if __name__ == "__main__":
    sys.exit(Hello().run())
```

## The folder
```
Hello\
  plugin.json                {"id": "yourname.hello", "name": "Hello", "executable": "hello.py", ...}
  hello.py
  infinidesktop_plugin.py    a copy of this module
```
InfiniDesktop runs `.py` and `.pyw` scripts with Python 3: the Python launcher (`pyw.exe`, from python.org's installer)
if it's there, otherwise `pythonw.exe` or `python.exe` on PATH. No console window opens. Other modules your plugin
imports go in the same folder (it's the script's folder, so Python finds them), or are installed in that Python.

Errors: an exception in a handler is written to InfiniDesktop's log with its traceback, and the plugin carries on; so is anything it writes to stderr (a script that fails before it connects, for example),
for plugins on the InfiniDesktop computer (InfiniDesktop Agent doesn't pass on a remote plugin's stderr yet). To
see everything (including `print`), run it through the harness: `PluginHarness.exe C:\path\to\Hello` shows the
plugin's output.

## What's in it

**`idp.Plugin`** (subclass it, set `name`):

| Handlers (override) | |
|---|---|
| `on_attach(w)` | a window appeared: draw it. `w.state` holds what it saved last time. |
| `on_resize(w)` | `width`, `height` or `scale` changed: draw it again |
| `on_visibility(w)` | `w.visible` changed: stop or restart animations |
| `on_pointer(w, e)` | `e.kind` "down"/"move"/"up"/"leave", `e.x`, `e.y`, `e.button` (1 left, 2 right), `e.modifiers` |
| `on_wheel`, `on_key`, `on_char`, `on_focus`, `on_frame`, `on_drop` | the rest of the input |
| `on_detach(w)` | the window is gone |
| `on_message(w, message)` | any other message (a dict) |

| Calls | |
|---|---|
| `every(seconds, fn)`, `after(seconds, fn)` → `Timer` (`.cancel()`) | timers, run on the handler thread |
| `post(fn, *args)` | run something on the handler thread from your own thread |
| `store_image(w, h, bgra)` → id, `replace_image`, `release_image` | pictures (premultiplied BGRA bytes) |
| `measure_text(text, size, bold, max_width)` → (width, height) | how big the host will draw a text |
| `open_file(path)`, `log(text)`, `exit()`, `instances` | |
| `send(type, **fields)` | any message the module doesn't wrap ([protocol](../../docs/plugin-protocol.md)) |

**`Instance`** (one per window): `id`, `width`, `height`, `scale`, `state`, `visible`, `focused`, `frameless`, `tag`
(your data); `present(ops)`, `save_state(text)`, `set_title(text)`, `request_resize`, `request_focus`,
`set_frameless`, `close`, `begin_drag(paths)`.

**Display list**: `rect`, `round_rect`, `outline`, `line`, `label(text, x, y, w, h, size, color, bold=, align=,
valign=, wrap=, italic=, mono=, runs=)`, `text_run(...)`, `picture(id, x, y, w, h, opacity=)`. They return plain dicts.

**Threads.** Handlers and timers run on the thread that called `run()`, one at a time. A second thread reads the pipe,
so `measure_text` (which waits for the answer) is fine inside a handler.

**Speed.** Fine for widgets, meters and text. Building big pictures pixel by pixel in Python is slow: the Counter
example's 64×64 picture is about the largest worth doing that way. Shared-memory pictures and GPU textures aren't in
the module (use C++ or C#).

**Not in the module:** shared-memory pictures and GPU textures (above), opening other plugins (`openPlugin`) and
sending them data (`toLinked`/`linked`), `hitTestText`, link speed tests (`echo`) and `showWindowLive`. Send the ones
that need no answer with `send()`; `hitTestText` can't be used (the module drops answers it didn't ask for).
For all of them: the C# SDK. The guide, [../GUIDE.md](../GUIDE.md), explains when each is worth it.
