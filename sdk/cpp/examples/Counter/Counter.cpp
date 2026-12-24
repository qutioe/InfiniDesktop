// Counter: an InfiniDesktop plugin in C++ (sdk/cpp). A button counts clicks; files dropped on it count too. The count
// is kept per window (saved state) and shown in its title bar.
//
// Shows: buttons (pointer down/move/up/leave), hover, dropped files, a picture (StoreImage), MeasureText, SetTitle,
// SaveState. Build: build.cmd, then copy this folder (plugin.json + Counter.exe) to
// %LOCALAPPDATA%\InfiniDesktop\plugins\Counter-cpp\ and add it from the canvas menu.

#include "../../InfiniDesktopPlugin.h"
#include <cmath>

namespace {

const uint32_t Background = 0xFF1B2230, Text = 0xFFE9EEF5, Dim = 0xFF8C97A8,
               Button = 0xFF2F6FC4, ButtonHover = 0xFF3B82DE, ButtonDown = 0xFF25599E;

// What each window remembers while it's open.
struct Window
{
    int count = 0;
    std::string lastDrop;
    bool hover = false, pressed = false, resetHover = false;
};

struct Counter : idp::Plugin
{
    Counter() : Plugin("Counter (C++)") {}

    int _badge = 0; // a picture shared by all windows

    static Window& Of(idp::Instance& w) { return *std::static_pointer_cast<Window>(w.Tag); }

    void OnAttach(idp::Instance& w) override
    {
        auto data = std::make_shared<Window>();
        if (w.State.rfind("count=", 0) == 0) data->count = atoi(w.State.c_str() + 6);
        w.Tag = data;
        if (_badge == 0) _badge = MakeBadge();
        Changed(w, false);
    }

    void OnResize(idp::Instance& w) override { Draw(w); }

    // The button fills the bottom of the window; "Reset" sits in the top-right corner.
    static bool InButton(const idp::Instance& w, double x, double y) { return x >= 12 && x <= w.Width - 12 && y >= w.Height - 52 && y <= w.Height - 12; }
    static bool InReset(const idp::Instance& w, double x, double y) { return x >= w.Width - 64 && y <= 28; }

    void OnPointer(idp::Instance& w, const idp::PointerEvent& e) override
    {
        Window& d = Of(w);
        Window before = d;
        if (e.IsLeave()) { d.hover = d.resetHover = false; }
        else
        {
            d.hover = InButton(w, e.X, e.Y);
            d.resetHover = InReset(w, e.X, e.Y);
            if (e.IsDown() && e.Button == 1 && d.hover) d.pressed = true;
            if (e.IsUp() && e.Button == 1)
            {
                if (d.pressed && d.hover) { d.count++; Changed(w, true); }
                else if (d.resetHover && d.count != 0) { d.count = 0; d.lastDrop.clear(); Changed(w, true); }
                d.pressed = false;
            }
        }
        if (d.hover != before.hover || d.pressed != before.pressed || d.resetHover != before.resetHover) Draw(w); // only when it looks different
    }

    void OnDrop(idp::Instance& w, const std::vector<std::string>& paths, double, double, int) override
    {
        Window& d = Of(w);
        d.count += (int)paths.size();
        if (!paths.empty())
        {
            const std::string& p = paths.back();
            size_t slash = p.find_last_of("\\/");
            d.lastDrop = slash == std::string::npos ? p : p.substr(slash + 1);
        }
        Changed(w, true);
    }

    void Changed(idp::Instance& w, bool save)
    {
        Window& d = Of(w);
        if (save) w.SaveState("count=" + std::to_string(d.count));
        w.SetTitle(d.count == 1 ? "1 so far" : std::to_string(d.count) + " so far");
        Draw(w);
    }

    void Draw(idp::Instance& w)
    {
        Window& d = Of(w);
        std::string number = std::to_string(d.count);
        double size = std::max(14.0, std::min(56.0, (w.Height - 90) * 0.7));
        // Where the number ends up (centred), so the badge can sit just left of it.
        auto [textWidth, textHeight] = MeasureText(number, size, true);
        double badge = size * 0.8, numberTop = 34, numberHeight = std::max(20.0, w.Height - 34 - 64);
        double left = (w.Width - textWidth) / 2 - badge - 10;

        idp::Ops ops = {
            idp::RoundRect(0, 0, w.Width, w.Height, 10, Background),
            idp::Label("Click, or drop files here", 12, 6, w.Width - 84, 22, 12, Dim),
            idp::Label("Reset", w.Width - 64, 6, 52, 22, 12, d.resetHover ? Text : Dim, false, idp::Trailing),
            idp::Picture(_badge, left, numberTop + (numberHeight - badge) / 2, badge, badge),
            idp::Label(number, 0, numberTop, w.Width, numberHeight, size, Text, true, idp::Center),
            idp::RoundRect(12, w.Height - 52, w.Width - 24, 40, 8, d.pressed && d.hover ? ButtonDown : d.hover ? ButtonHover : Button),
            idp::Label("Add one", 12, w.Height - 52, w.Width - 24, 40, 14, Text, true, idp::Center),
        };
        if (!d.lastDrop.empty())
            ops.push_back(idp::Label("last: " + d.lastDrop, 12, numberTop + numberHeight - 18, w.Width - 24, 18, 11, Dim, false, idp::Center));
        w.Present(ops);
    }

    // A 64×64 round badge with a soft gradient, as premultiplied BGRA.
    int MakeBadge()
    {
        const int n = 64;
        std::vector<uint8_t> px(n * n * 4);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                double dx = x + 0.5 - n / 2.0, dy = y + 0.5 - n / 2.0, r = std::sqrt(dx * dx + dy * dy);
                double a = std::clamp(n / 2.0 - r, 0.0, 1.0); // smooth edge
                double t = (double)y / n;
                uint8_t* p = &px[(y * n + x) * 4];
                p[0] = (uint8_t)(a * (230 - 80 * t)); // blue
                p[1] = (uint8_t)(a * (170 - 60 * t)); // green
                p[2] = (uint8_t)(a * (90 + 120 * t)); // red
                p[3] = (uint8_t)(a * 255);
            }
        return StoreImage(n, n, px.data());
    }
};

} // namespace

int main(int argc, char** argv) { return Counter().Run(argc, argv); }
