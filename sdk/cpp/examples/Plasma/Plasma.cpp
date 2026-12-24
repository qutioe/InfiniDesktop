// Plasma: an InfiniDesktop plugin in C++ (sdk/cpp). An animated picture, drawn about 30 times a second into shared
// memory that InfiniDesktop reads directly (nothing goes through the pipe but "it changed"). It stops while the window
// isn't on screen; a click pauses it.
//
// Shows: SharedPicture (each frame drawn into the window's own buffer, then copied in with Write, so InfiniDesktop
// can read it between frames), animation that stops when hidden.
// Build: build.cmd, then copy this folder (plugin.json + Plasma.exe) to
// %LOCALAPPDATA%\InfiniDesktop\plugins\Plasma-cpp\ and add it from the canvas menu.

#include "../../InfiniDesktopPlugin.h"
#include <cmath>

namespace {

struct Window
{
    std::unique_ptr<idp::SharedPicture> picture;
    std::vector<uint8_t> pixels; // the frame being drawn, copied into the picture when done
    bool paused = false;
};

// sin() from a table: a frame needs a million of them.
struct Sine
{
    static constexpr int N = 4096;
    float table[N];
    Sine() { for (int i = 0; i < N; i++) table[i] = (float)std::sin(i * 6.283185307179586 / N); }
    float operator()(double x) const { return table[(unsigned)(long long)(x * (N / 6.283185307179586)) & (N - 1)]; }
};
const Sine Sin;

struct Plasma : idp::Plugin
{
    Plasma() : Plugin("Plasma (C++)") {}

    int _timer = 0;
    double _t = 0;

    static Window& Of(idp::Instance& w) { return *std::static_pointer_cast<Window>(w.Tag); }

    void OnAttach(idp::Instance& w) override
    {
        w.Tag = std::make_shared<Window>();
        Fit(w);
        if (_timer == 0) _timer = Every(33, [this] { Frame(); });
    }

    void OnDetach(idp::Instance& w) override
    {
        Of(w).picture.reset(); // releases it in InfiniDesktop too
        if (Instances().size() == 1) { CancelTimer(_timer); _timer = 0; }
    }

    void OnResize(idp::Instance& w) override { Fit(w); }

    void OnPointer(idp::Instance& w, const idp::PointerEvent& e) override
    {
        if (e.IsUp() && e.Button == 1) Of(w).paused = !Of(w).paused;
    }

    // A picture as many pixels as the window shows (Width·Scale), at most 400 wide: it's stretched beyond that (a
    // plasma is soft anyway).
    void Fit(idp::Instance& w)
    {
        double s = std::min(w.Scale, 400.0 / std::max(1.0, w.Width));
        int pw = std::max(1, (int)(w.Width * s)), ph = std::max(1, (int)(w.Height * s));
        Window& d = Of(w);
        if (!d.picture || d.picture->Width != pw || d.picture->Height != ph)
        {
            d.picture.reset();
            d.picture = CreateSharedPicture(pw, ph);
            d.pixels.assign((size_t)pw * ph * 4, 0);
            Paint(d);
        }
        w.Present({ idp::Picture(d.picture->Id, 0, 0, w.Width, w.Height) });
    }

    void Frame()
    {
        _t += 0.033;
        for (auto& [id, w] : Instances())
        {
            Window& d = Of(*w);
            if (w->Visible && !d.paused && d.picture) Paint(d); // the window's display list stays the same
        }
    }

    void Paint(Window& d)
    {
        idp::SharedPicture& p = *d.picture;
        for (int y = 0; y < p.Height; y++)
        {
            uint8_t* row = d.pixels.data() + (size_t)y * p.Stride();
            double v = (double)y / p.Height, rowWave = Sin(v * 7 - _t * 1.3);
            for (int x = 0; x < p.Width; x++)
            {
                double u = (double)x / p.Width, du = u - 0.5, dv = v - 0.5;
                double k = Sin(u * 9 + _t) + rowWave + Sin((u + v) * 6 + _t * 0.7) + Sin(std::sqrt(du * du + dv * dv) * 18 - _t * 2);
                row[x * 4 + 0] = (uint8_t)(128 + 127 * Sin(k * 3.14159 + 2.0 + 6.283185307179586)); // blue
                row[x * 4 + 1] = (uint8_t)(128 + 127 * Sin(k * 3.14159 + 1.0 + 6.283185307179586)); // green
                row[x * 4 + 2] = (uint8_t)(128 + 127 * Sin(k * 3.14159 + 6.283185307179586));       // red
                row[x * 4 + 3] = 255;                                                                // opaque
            }
        }
        p.Write(d.pixels.data()); // marked "being written" only while it's copied in
    }
};

} // namespace

int main(int argc, char** argv) { return Plasma().Run(argc, argv); }
