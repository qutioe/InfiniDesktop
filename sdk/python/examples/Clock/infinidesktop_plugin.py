"""An InfiniDesktop plugin in Python: one module, standard library only. Phase 41.

A plugin is a small program InfiniDesktop starts with ``--pipe <name>``. It never opens a window: it sends a display
list (rectangles, lines, text, pictures) for each of its windows on the canvas, and gets the user's input as messages.
The protocol is described in docs/plugin-protocol.md; this module is a thin layer over it.

    import sys
    import infinidesktop_plugin as idp

    class Hello(idp.Plugin):
        name = "Hello"

        def on_attach(self, w):
            self.draw(w)

        def on_resize(self, w):
            self.draw(w)

        def draw(self, w):
            w.present([idp.rect(0, 0, w.width, w.height, 0xFF202833),
                       idp.label("Hello", 0, 0, w.width, w.height, 24, 0xFFFFFFFF, bold=True, align=idp.CENTER)])

    if __name__ == "__main__":
        sys.exit(Hello().run())

Put this file next to your script, and name the script in plugin.json ("executable": "hello.py"); InfiniDesktop runs
it with Python 3.8 or newer (the py launcher from python.org, or Python on PATH). Test it without InfiniDesktop:
tools\\PluginHarness\\PluginHarness.exe <the plugin's folder>.

Threads: every on_... handler and every timer runs on the thread that called run(), one at a time, so a plugin needs no
locks of its own. Messages are read on a second thread; that's why measure_text() can wait for the host's answer from
inside a handler. From your own threads, use post().

Windows only. MIT license (see LICENSE in the sdk folder; InfiniDesktop itself is GPL-3.0). Written by Claude Code (Anthropic).
"""

import heapq
import itertools
import json
import os
import queue
import struct
import sys
import threading
import time

PROTOCOL_VERSION = 1
MAX_STATE_CHARS = 64 * 1024
MAX_IMAGE_SIDE = 16384
MAX_JSON_BYTES = 4 * 1024 * 1024
MAX_BINARY_BYTES = 64 * 1024 * 1024

# Modifier keys (pointer, wheel, key and drop messages).
SHIFT, CTRL, ALT = 1, 2, 4
# Text alignment (align and valign).
LEADING, CENTER, TRAILING = 0, 1, 2
TOP, BOTTOM = 0, 2

# Display-list kinds.
FILL_RECT, STROKE_RECT, FILL_ROUND_RECT, STROKE_ROUND_RECT, LINE, TEXT, IMAGE = range(7)


# ─────────────────────────────────────────── Display list ───────────────────────────────────────────
# Each op is a dict as the protocol has it; these helpers fill one in. Coordinates are the window's DIPs (1/96 inch)
# with (0, 0) at its top-left; colors are 0xAARRGGBB.

def _op(kind, x, y, w, h, **fields):
    op = {"Kind": kind, "X": x, "Y": y, "W": w, "H": h}
    for key, value in fields.items():
        if value:  # 0, False, "" and None are the defaults: left out
            op[key] = value
    return op


def rect(x, y, w, h, color):
    return _op(FILL_RECT, x, y, w, h, Color=color)


def round_rect(x, y, w, h, radius, color):
    return _op(FILL_ROUND_RECT, x, y, w, h, Color=color, Radius=radius)


def outline(x, y, w, h, radius, color, thickness=1):
    """An outline; with a radius, rounded."""
    return _op(STROKE_ROUND_RECT if radius > 0 else STROKE_RECT, x, y, w, h, Color=color, Radius=radius, Thickness=thickness)


def line(x0, y0, x1, y1, color, thickness=1):
    return _op(LINE, x0, y0, x1 - x0, y1 - y0, Color=color, Thickness=thickness)


def label(text, x, y, w, h, size, color, bold=False, align=LEADING, valign=CENTER, wrap=False, italic=False, mono=False, runs=None):
    """Text in Segoe UI (Consolas with mono) laid out in the rectangle. Without wrap: one line, cut with "…".
    runs: styled spans, made with text_run()."""
    return _op(TEXT, x, y, w, h, Text=text, FontSize=size, Color=color, Bold=bold, Align=align, VAlign=valign, Wrap=wrap,
               Italic=italic, Mono=mono, Runs=runs or None)


def text_run(start, length, bold=False, italic=False, mono=False, underline=False, strike=False, color=0, size=0):
    """A styled span of a label's text: characters [start, start + length), counted in UTF-16 units as the host does
    (the same as Python's for text without emoji and other characters beyond U+FFFF)."""
    run = {"Start": start, "Length": length}
    for key, value in (("Bold", bold), ("Italic", italic), ("Mono", mono), ("Underline", underline),
                       ("Strike", strike), ("Color", color), ("FontSize", size)):
        if value:
            run[key] = value
    return run


def picture(image_id, x, y, w, h, opacity=1.0):
    """A picture from store_image(), stretched into the rectangle."""
    return _op(IMAGE, x, y, w, h, ImageId=image_id, Opacity=0 if opacity >= 1 else opacity)


# ─────────────────────────────────────────── The pipe ───────────────────────────────────────────

class _Pipe:
    """The connection to InfiniDesktop: a named pipe opened overlapped (with a synchronous handle Windows runs reads and
    writes one at a time, so the reader thread's waiting read would hold up every send)."""

    def __init__(self, name, timeout=5.0):
        import _winapi  # CPython's own Windows calls (multiprocessing uses them the same way)
        self._w = _winapi
        path = r"\\.\pipe" + "\\" + name
        deadline = time.monotonic() + timeout
        while True:
            try:
                self._h = _winapi.CreateFile(path, _winapi.GENERIC_READ | _winapi.GENERIC_WRITE, 0, _winapi.NULL,
                                             _winapi.OPEN_EXISTING, _winapi.FILE_FLAG_OVERLAPPED, _winapi.NULL)
                break
            except OSError as e:
                if getattr(e, "winerror", None) != 231 or time.monotonic() > deadline:  # 231: all pipe instances busy
                    raise
                _winapi.WaitNamedPipe(path, 200)
        self._write_lock = threading.Lock()

    def send(self, body, binary=b""):
        if len(body) > MAX_JSON_BYTES or len(binary) > MAX_BINARY_BYTES:
            raise ValueError("message too large")
        frame = struct.pack("<ii", len(body), len(binary)) + body + binary
        with self._write_lock:
            view = memoryview(frame)
            while len(view):
                ov, _ = self._w.WriteFile(self._h, view[:1 << 20], overlapped=True)
                done, _ = ov.GetOverlappedResult(True)
                if done <= 0:
                    raise BrokenPipeError()
                view = view[done:]

    def _read(self, count):
        parts, left = [], count
        while left:
            ov, _ = self._w.ReadFile(self._h, min(left, 1 << 20), overlapped=True)
            done, _ = ov.GetOverlappedResult(True)
            if done <= 0:
                raise BrokenPipeError()
            parts.append(ov.getbuffer()[:done])
            left -= done
        return b"".join(parts)

    def receive(self):
        """The next (message dict, binary bytes); raises OSError once the host has gone."""
        json_length, binary_length = struct.unpack("<ii", self._read(8))
        if not 0 < json_length <= MAX_JSON_BYTES or not 0 <= binary_length <= MAX_BINARY_BYTES:
            raise OSError("bad frame")
        body = self._read(json_length)
        binary = self._read(binary_length) if binary_length else b""
        return json.loads(body.decode("utf-8")), binary

    def close(self):
        try:
            self._w.CloseHandle(self._h)
        except OSError:
            pass


def _encode(message):
    # Whole numbers stay integers (the host reads ints and colors from them); NaN and infinity aren't JSON.
    return json.dumps(message, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8")


# ─────────────────────────────────────────── Windows ───────────────────────────────────────────

class Instance:
    """One of the plugin's windows on the canvas. One process serves all of them (unless plugin.json says
    "processPerInstance"), so keep per-window data per Instance, in .tag for example."""

    def __init__(self, owner, instance_id):
        self._owner = owner
        self.id = instance_id
        self.width = 0.0
        self.height = 0.0
        self.scale = 1.0       # device pixels per DIP: a picture width*scale pixels wide is sharp
        self.state = None      # what save_state() saved last (given back on attach), or None
        self.visible = True    # False: not on screen (another desktop shown); stop animating
        self.focused = False
        self.frameless = False  # the user made it frameless: nothing is drawn around it
        self.tag = None        # your own data

    def _send(self, type_, **fields):
        self._owner.send(type_, Instance=self.id, **fields)

    def present(self, ops):
        """Replaces what the host draws for this window. Send it only when the picture changes."""
        self._send("present", Ops=list(ops))

    def save_state(self, state):
        """Saved in the desktop's layout file (up to 64K characters) and given back as .state on the next attach."""
        if state is not None and len(state.encode("utf-16-le")) // 2 > MAX_STATE_CHARS:
            raise ValueError("state is limited to 64K characters")
        self.state = state
        self._send("saveState", State=state)

    def request_resize(self, width, height):
        self._send("requestResize", Width=width, Height=height)

    def request_focus(self):
        self._send("requestFocus")

    def set_title(self, title):
        """Shown after the plugin's name in the title bar and the window lists ("page 3 of 12"); "" clears it."""
        self._send("setTitle", Text=title or "")

    def set_frameless(self, frameless):
        self._send("setFrameless", Flag=bool(frameless))

    def close(self):
        """Closes this window, as its ✕ would (it can be reopened)."""
        self._send("requestClose")

    def begin_drag(self, paths):
        """While a button is down: drags these files out of the window (onto the canvas, or another plugin)."""
        self._send("beginDrag", Paths=list(paths))


class PointerEvent:
    __slots__ = ("kind", "x", "y", "button", "modifiers")

    def __init__(self, kind, x, y, button, modifiers):
        self.kind = kind            # "down", "move", "up" or "leave"
        self.x, self.y = x, y       # in the window's DIPs
        self.button = button        # down/up: 1 left, 2 right (only with "rightClick" in plugin.json); 0 on move/leave
        self.modifiers = modifiers  # SHIFT | CTRL | ALT

    def __repr__(self):
        return f"PointerEvent({self.kind} {self.x:.0f},{self.y:.0f} button {self.button})"


class Timer:
    """From Plugin.every() and Plugin.after(); cancel() stops it."""

    def __init__(self, owner, period):
        self._owner = owner
        self.period = period
        self.cancelled = False

    def cancel(self):
        self.cancelled = True


# ─────────────────────────────────────────── The plugin ───────────────────────────────────────────

class Plugin:
    name = "Python plugin"

    def __init__(self):
        self._pipe = None
        self._work = queue.Queue()
        self._timers = []  # heap of (due, sequence, timer, fn)
        self._sequence = itertools.count()
        self._exiting = threading.Event()
        self._instances = {}
        self._next_image = itertools.count(1)
        self._next_request = itertools.count(1)
        self._pending = {}
        self._pending_lock = threading.Lock()

    # ── Handlers (all on the handler thread) ──
    def on_attach(self, w): """A window became live: draw it (present)."""
    def on_detach(self, w): """It's gone (closed, or its desktop unloaded)."""
    def on_resize(self, w): """width, height or scale changed: draw it again."""
    def on_visibility(self, w): """.visible changed."""
    def on_pointer(self, w, e): """A PointerEvent. After "down", the moves and the "up" come here even outside the window."""
    def on_wheel(self, w, x, y, delta, modifiers): """delta: 120 a notch, positive = away from you."""
    def on_key(self, w, virtual_key, down, modifiers): """Only while focused."""
    def on_char(self, w, text): """Typed characters, only while focused."""
    def on_focus(self, w): """.focused changed."""
    def on_frame(self, w): """.frameless changed."""
    def on_drop(self, w, paths, x, y, modifiers): """Files or folders dropped onto the window."""
    def on_message(self, w, message): """Any other message from the host (w is None if it names no window)."""

    @property
    def instances(self):
        """The windows currently attached (handler thread)."""
        return list(self._instances.values())

    # ── Running ──
    def run(self, args=None):
        """Connects to InfiniDesktop (from "--pipe <name>") and runs until it says shutdown or goes away. Returns the
        exit code."""
        args = sys.argv[1:] if args is None else args
        if "--pipe" not in args or args.index("--pipe") + 1 >= len(args):
            print(f"{self.name} is an InfiniDesktop plugin: InfiniDesktop starts it (with --pipe <name>).\n"
                  "To try it without InfiniDesktop: PluginHarness.exe <this plugin's folder>", file=sys.stderr)
            return 2
        try:
            self._pipe = _Pipe(args[args.index("--pipe") + 1])
        except OSError as e:
            print(f"Couldn't connect to InfiniDesktop: {e}", file=sys.stderr)
            return 2
        self.send("hello", Version=PROTOCOL_VERSION, Name=self.name)
        reader = threading.Thread(target=self._read_loop, name="Plugin reader", daemon=True)
        reader.start()
        self._handler_loop()
        self._pipe.close()
        return 0

    def exit(self):
        """Ends run() (after the current handler)."""
        self._exiting.set()
        self._work.put(None)

    def post(self, fn, *args):
        """Runs fn(*args) on the handler thread (from any thread)."""
        self._work.put(lambda: fn(*args))

    def every(self, seconds, fn):
        """Runs fn() on the handler thread every so many seconds (first after one interval). Returns a Timer."""
        return self._add_timer(seconds, seconds, fn)

    def after(self, seconds, fn):
        """Runs fn() once, after so many seconds. Returns a Timer."""
        return self._add_timer(seconds, 0, fn)

    def _add_timer(self, first, period, fn):
        timer = Timer(self, period)

        def add():
            heapq.heappush(self._timers, (time.monotonic() + max(0.0, first), next(self._sequence), timer, fn))
        if threading.current_thread() is self._handler_thread():
            add()
        else:
            self.post(add)
        return timer

    def _handler_thread(self):
        return getattr(self, "_handler", None)

    # ── Sending ──
    def send(self, type_, binary=b"", **fields):
        """Sends any message (see docs/plugin-protocol.md), for what this module doesn't wrap. Fields that are None are
        left out."""
        message = {"Type": type_}
        message.update((k, v) for k, v in fields.items() if v is not None)
        try:
            self._pipe.send(_encode(message), binary)
        except OSError:
            self.exit()  # the host has gone

    def store_image(self, width, height, bgra):
        """Uploads a picture (premultiplied BGRA bytes, 4*width a row); returns its id for picture(). Ids are shared by
        all windows of this plugin."""
        image_id = next(self._next_image)
        self.replace_image(image_id, width, height, bgra)
        return image_id

    def replace_image(self, image_id, width, height, bgra):
        """New pixels for a stored picture (the windows showing it update)."""
        if not (1 <= width <= MAX_IMAGE_SIDE and 1 <= height <= MAX_IMAGE_SIDE):
            raise ValueError("pictures are 1..16384 pixels per side")
        if len(bgra) != width * height * 4:
            raise ValueError("expected width*height*4 bytes of BGRA")
        self.send("storeImage", binary=bytes(bgra), ImageId=image_id, Width=width, Height=height)

    def release_image(self, image_id):
        self.send("releaseImage", ImageId=image_id)

    def open_file(self, path):
        """Opens a file or folder the way a double-click would."""
        self.send("openFile", Path=path)

    def log(self, text):
        """A line in InfiniDesktop's log."""
        self.send("log", Text=text)

    def measure_text(self, text, size, bold=False, max_width=0):
        """(width, height) of the text as the host will draw it, in DIPs (max_width 0: one line). Waits up to 2 s;
        (0, 0) if there's no answer."""
        answer = self._ask("measureText", Text=text, FontSize=size, Bold=bold or None, MaxWidth=max_width or None)
        return (answer.get("Width", 0), answer.get("Height", 0)) if answer else (0, 0)

    @staticmethod
    def is_local():
        """True when this plugin runs on the computer InfiniDesktop shows it on (not through InfiniDesktop Agent)."""
        return not os.environ.get("INFINIDESKTOP_LINK")

    def _ask(self, type_, **fields):
        request = next(self._next_request)
        done = threading.Event()
        with self._pending_lock:
            self._pending[request] = [done, None]
        self.send(type_, RequestId=request, **fields)
        done.wait(2.0)
        with self._pending_lock:
            return self._pending.pop(request)[1]

    # ── Inside ──
    def _handler_loop(self):
        self._handler = threading.current_thread()
        while not self._exiting.is_set():
            # One timer that's due, then everything that has arrived meanwhile: a timer slower than its period mustn't
            # keep clicks, resizes and "you're hidden" waiting.
            timeout = None
            while self._timers and self._timers[0][2].cancelled:
                heapq.heappop(self._timers)
            if self._timers:
                due, _, timer, fn = self._timers[0]
                now = time.monotonic()
                if due <= now:
                    heapq.heappop(self._timers)
                    if timer.period > 0:
                        next_due = due + timer.period
                        if next_due < now:
                            next_due = now + timer.period  # fell behind: no burst
                        heapq.heappush(self._timers, (next_due, next(self._sequence), timer, fn))
                    self._call(fn)
                    timeout = 0
                else:
                    timeout = due - now
            try:
                work = self._work.get(timeout=timeout)
                while not self._exiting.is_set():
                    if work is not None:
                        self._call(work)
                    if self._timers and self._timers[0][0] <= time.monotonic():
                        if self._work.qsize() == 0:
                            break
                    work = self._work.get_nowait()
            except queue.Empty:
                continue

    def _call(self, fn):
        try:
            fn()
        except Exception as e:  # one failed handler doesn't end the plugin
            import traceback
            self.log(f"{self.name}: a handler failed: {e!r}\n{traceback.format_exc()}")

    def _read_loop(self):
        try:
            while True:
                m, _binary = self._pipe.receive()
                kind = m.get("Type")
                if kind == "measured":
                    with self._pending_lock:
                        pending = self._pending.get(m.get("RequestId"))
                        if pending:
                            pending[1] = m
                            pending[0].set()
                    continue
                if kind == "shutdown":
                    break
                self._work.put(lambda m=m: self._dispatch(m))
        except (OSError, ValueError):
            pass
        self.exit()  # the host said shutdown, or has gone: don't linger

    def _dispatch(self, m):
        kind, instance_id = m.get("Type"), m.get("Instance")
        w = self._instances.get(instance_id)
        if kind == "attach":
            if w is None:
                w = self._instances[instance_id] = Instance(self, instance_id)
            w.width, w.height = m.get("Width", 0), m.get("Height", 0)
            w.scale = m.get("Scale") or 1.0
            w.state = m.get("State")
            self.on_attach(w)
            return
        if w is None and instance_id is not None:
            return  # a window we don't know (any more)
        if kind == "detach":
            self.on_detach(w)
            self._instances.pop(instance_id, None)
        elif kind == "resize":
            w.width, w.height = m.get("Width", 0), m.get("Height", 0)
            w.scale = m.get("Scale") or w.scale
            self.on_resize(w)
        elif kind == "visibility":
            w.visible = bool(m.get("Flag"))
            self.on_visibility(w)
        elif kind == "pointer":
            self.on_pointer(w, PointerEvent(m.get("Kind"), m.get("X", 0), m.get("Y", 0), m.get("Code", 0), m.get("Modifiers", 0)))
        elif kind == "wheel":
            self.on_wheel(w, m.get("X", 0), m.get("Y", 0), m.get("Delta", 0), m.get("Modifiers", 0))
        elif kind == "key":
            self.on_key(w, m.get("Code", 0), bool(m.get("Flag")), m.get("Modifiers", 0))
        elif kind == "char":
            self.on_char(w, m.get("Text", ""))
        elif kind == "focus":
            w.focused = bool(m.get("Flag"))
            self.on_focus(w)
        elif kind == "frame":
            w.frameless = bool(m.get("Flag"))
            self.on_frame(w)
        elif kind == "drop":
            self.on_drop(w, m.get("Paths") or [], m.get("X", 0), m.get("Y", 0), m.get("Modifiers", 0))
        else:
            self.on_message(w, m)
