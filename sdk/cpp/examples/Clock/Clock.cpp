// Clock: an InfiniDesktop plugin in C++ (sdk/cpp). It shows the time, redraws once a second while it's on screen,
// and a click switches the seconds on or off (remembered per window, in its saved state).
//
// Shows: timers (Every), Visible, resizing, clicks, SaveState.
// Build: build.cmd (MinGW g++ or MSVC cl), then copy this folder (plugin.json + Clock.exe) to
// %LOCALAPPDATA%\InfiniDesktop\plugins\Clock-cpp\ and add it from the canvas menu.

#include "../../InfiniDesktopPlugin.h"
#include <ctime>

namespace {

const uint32_t Background = 0xFF1B2230, Face = 0xFFE9EEF5, Dim = 0xFF8C97A8;

struct Clock : idp::Plugin
{
    Clock() : Plugin("Clock (C++)") {}

    int _timer = 0;

    void OnAttach(idp::Instance& w) override
    {
        Draw(w);
        if (_timer == 0) _timer = Every(1000, [this] { Tick(); }); // one timer for every window
    }

    void OnDetach(idp::Instance&) override
    {
        if (Instances().size() == 1) { CancelTimer(_timer); _timer = 0; } // that was the last one
    }

    void OnResize(idp::Instance& w) override { Draw(w); }
    void OnVisibility(idp::Instance& w) override { if (w.Visible) Draw(w); }

    void OnPointer(idp::Instance& w, const idp::PointerEvent& e) override
    {
        if (!e.IsUp() || e.Button != 1) return;
        w.SaveState(ShowSeconds(w) ? "seconds=off" : "seconds=on");
        Draw(w);
    }

    void Tick()
    {
        for (auto& [id, w] : Instances())
            if (w->Visible) Draw(*w); // nothing to draw for a window nobody sees
    }

    static bool ShowSeconds(const idp::Instance& w) { return w.State != "seconds=off"; }

    void Draw(idp::Instance& w)
    {
        time_t now = time(nullptr);
        tm local{};
        localtime_s(&local, &now);
        char timeText[16], dateText[64];
        strftime(timeText, sizeof timeText, ShowSeconds(w) ? "%H:%M:%S" : "%H:%M", &local);
        strftime(dateText, sizeof dateText, "%A %d %B %Y", &local);

        double size = std::min(w.Height * 0.42, w.Width / (ShowSeconds(w) ? 4.6 : 3.0));
        w.Present({
            idp::RoundRect(0, 0, w.Width, w.Height, 10, Background),
            idp::Label(timeText, 0, 0, w.Width, w.Height * 0.72, size, Face, true, idp::Center, idp::Bottom),
            idp::Label(dateText, 8, w.Height * 0.72, w.Width - 16, w.Height * 0.22, std::max(9.0, size * 0.28), Dim, false, idp::Center, idp::Top),
        });
    }
};

} // namespace

int main(int argc, char** argv) { return Clock().Run(argc, argv); }
