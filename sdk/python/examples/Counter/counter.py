"""Counter: an InfiniDesktop plugin in Python (sdk/python). A button counts clicks; files dropped on it count too.
The count is kept per window (saved state) and shown in its title bar.

Shows: buttons (pointer down/move/up/leave), hover, dropped files, a picture (store_image), measure_text, set_title,
save_state. Try it: copy this folder to %LOCALAPPDATA%\\InfiniDesktop\\plugins\\Counter-python\\ and add it from the
canvas menu.
"""

import math
import os
import sys

import infinidesktop_plugin as idp

BACKGROUND, TEXT, DIM = 0xFF1B2230, 0xFFE9EEF5, 0xFF8C97A8
BUTTON, BUTTON_HOVER, BUTTON_DOWN = 0xFF2F6FC4, 0xFF3B82DE, 0xFF25599E


class Window:
    """What each window remembers while it's open."""

    def __init__(self, count):
        self.count = count
        self.last_drop = ""
        self.hover = self.pressed = self.reset_hover = False

    def looks(self):
        return self.hover, self.pressed, self.reset_hover


class Counter(idp.Plugin):
    name = "Counter (Python)"
    badge = 0  # a picture shared by all windows

    def on_attach(self, w):
        count = 0
        if w.state and w.state.startswith("count="):
            try:
                count = int(w.state[6:])
            except ValueError:
                pass
        w.tag = Window(count)
        if not self.badge:
            self.badge = self.make_badge()
        self.changed(w, save=False)

    def on_resize(self, w):
        self.draw(w)

    # The button fills the bottom of the window; "Reset" sits in the top-right corner.
    @staticmethod
    def in_button(w, x, y):
        return 12 <= x <= w.width - 12 and w.height - 52 <= y <= w.height - 12

    @staticmethod
    def in_reset(w, x, y):
        return x >= w.width - 64 and y <= 28

    def on_pointer(self, w, e):
        d = w.tag
        before = d.looks()
        if e.kind == "leave":
            d.hover = d.reset_hover = False
        else:
            d.hover = self.in_button(w, e.x, e.y)
            d.reset_hover = self.in_reset(w, e.x, e.y)
            if e.kind == "down" and e.button == 1 and d.hover:
                d.pressed = True
            if e.kind == "up" and e.button == 1:
                if d.pressed and d.hover:
                    d.count += 1
                    self.changed(w)
                elif d.reset_hover and d.count:
                    d.count, d.last_drop = 0, ""
                    self.changed(w)
                d.pressed = False
        if d.looks() != before:
            self.draw(w)  # only when it looks different

    def on_drop(self, w, paths, x, y, modifiers):
        d = w.tag
        d.count += len(paths)
        if paths:
            d.last_drop = os.path.basename(paths[-1].rstrip("\\/"))
        self.changed(w)

    def changed(self, w, save=True):
        d = w.tag
        if save:
            w.save_state(f"count={d.count}")
        w.set_title("1 so far" if d.count == 1 else f"{d.count} so far")
        self.draw(w)

    def draw(self, w):
        d = w.tag
        number = str(d.count)
        size = max(14.0, min(56.0, (w.height - 90) * 0.7))
        # Where the number ends up (centred), so the badge can sit just left of it.
        text_width, _ = self.measure_text(number, size, bold=True)
        badge = size * 0.8
        number_top, number_height = 34, max(20.0, w.height - 34 - 64)
        left = (w.width - text_width) / 2 - badge - 10
        button = BUTTON_DOWN if d.pressed and d.hover else BUTTON_HOVER if d.hover else BUTTON
        ops = [
            idp.round_rect(0, 0, w.width, w.height, 10, BACKGROUND),
            idp.label("Click, or drop files here", 12, 6, w.width - 84, 22, 12, DIM),
            idp.label("Reset", w.width - 64, 6, 52, 22, 12, TEXT if d.reset_hover else DIM, align=idp.TRAILING),
            idp.picture(self.badge, left, number_top + (number_height - badge) / 2, badge, badge),
            idp.label(number, 0, number_top, w.width, number_height, size, TEXT, bold=True, align=idp.CENTER),
            idp.round_rect(12, w.height - 52, w.width - 24, 40, 8, button),
            idp.label("Add one", 12, w.height - 52, w.width - 24, 40, 14, TEXT, bold=True, align=idp.CENTER),
        ]
        if d.last_drop:
            ops.append(idp.label("last: " + d.last_drop, 12, number_top + number_height - 18, w.width - 24, 18, 11, DIM,
                                 align=idp.CENTER))
        w.present(ops)

    def make_badge(self):
        """A 64x64 round badge with a soft gradient, as premultiplied BGRA."""
        n = 64
        px = bytearray(n * n * 4)
        for y in range(n):
            t = y / n
            for x in range(n):
                r = math.hypot(x + 0.5 - n / 2, y + 0.5 - n / 2)
                a = min(1.0, max(0.0, n / 2 - r))  # smooth edge
                i = (y * n + x) * 4
                px[i:i + 4] = bytes((int(a * (230 - 80 * t)), int(a * (170 - 60 * t)), int(a * (90 + 120 * t)), int(a * 255)))
        return self.store_image(n, n, px)


if __name__ == "__main__":
    sys.exit(Counter().run())
