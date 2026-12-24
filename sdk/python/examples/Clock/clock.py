"""Clock: an InfiniDesktop plugin in Python (sdk/python). It shows the time, redraws once a second while it's on
screen, and a click switches the seconds on or off (remembered per window, in its saved state).

Shows: timers (every), visible, resizing, clicks, save_state.
Try it: copy this folder to %LOCALAPPDATA%\\InfiniDesktop\\plugins\\Clock-python\\ and add it from the canvas menu.
"""

import sys
import time

import infinidesktop_plugin as idp

BACKGROUND, FACE, DIM = 0xFF1B2230, 0xFFE9EEF5, 0xFF8C97A8


class Clock(idp.Plugin):
    name = "Clock (Python)"
    timer = None

    def on_attach(self, w):
        self.draw(w)
        if self.timer is None:
            self.timer = self.every(1.0, self.tick)  # one timer for every window

    def on_detach(self, w):
        if len(self.instances) == 1:  # that was the last one
            self.timer.cancel()
            self.timer = None

    def on_resize(self, w):
        self.draw(w)

    def on_visibility(self, w):
        if w.visible:
            self.draw(w)

    def on_pointer(self, w, e):
        if e.kind == "up" and e.button == 1:
            w.save_state("seconds=off" if self.show_seconds(w) else "seconds=on")
            self.draw(w)

    def tick(self):
        for w in self.instances:
            if w.visible:  # nothing to draw for a window nobody sees
                self.draw(w)

    @staticmethod
    def show_seconds(w):
        return w.state != "seconds=off"

    def draw(self, w):
        now = time.localtime()
        seconds = self.show_seconds(w)
        size = min(w.height * 0.42, w.width / (4.6 if seconds else 3.0))
        w.present([
            idp.round_rect(0, 0, w.width, w.height, 10, BACKGROUND),
            idp.label(time.strftime("%H:%M:%S" if seconds else "%H:%M", now), 0, 0, w.width, w.height * 0.72, size, FACE,
                      bold=True, align=idp.CENTER, valign=idp.BOTTOM),
            idp.label(time.strftime("%A %d %B %Y", now), 8, w.height * 0.72, w.width - 16, w.height * 0.22,
                      max(9.0, size * 0.28), DIM, align=idp.CENTER, valign=idp.TOP),
        ])


if __name__ == "__main__":
    sys.exit(Clock().run())
