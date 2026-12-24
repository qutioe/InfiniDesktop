// InfiniDesktopPlugin.h: an InfiniDesktop plugin in C++, in one header. Phase 41.
//
// A plugin is a small program InfiniDesktop starts with "--pipe <name>". It never opens a window: it sends a display list
// (rectangles, lines, text, pictures) for each of its windows on the canvas, and gets the user's input as messages.
// The protocol is described in docs/plugin-protocol.md; this header is a thin layer over it.
//
//   #include "InfiniDesktopPlugin.h"
//   struct Hello : idp::Plugin {
//       Hello() : Plugin("Hello") {}
//       void OnAttach(idp::Instance& w) override { Draw(w); }
//       void OnResize(idp::Instance& w) override { Draw(w); }
//       void Draw(idp::Instance& w) {
//           w.Present({ idp::Rect(0, 0, w.Width, w.Height, 0xFF202833),
//                       idp::Label("Hello", 0, 0, w.Width, w.Height, 24, 0xFFFFFFFF, true, idp::Center) });
//       }
//   };
//   int main(int argc, char** argv) { return Hello().Run(argc, argv); }
//
// Build: C++17, Windows only, no other libraries.
//   MinGW:  g++ -std=c++17 -O2 -static hello.cpp -o Hello.exe
//   MSVC:   cl /std:c++17 /EHsc /O2 /utf-8 hello.cpp /Fe:Hello.exe
// Test without InfiniDesktop: tools\PluginHarness\PluginHarness.exe <the plugin's folder>
//
// Threads: every On... handler and every timer runs on the thread that called Run(), one at a time, so a plugin needs
// no locks of its own. Messages are read on a second thread; that's why MeasureText() can wait for the host's answer
// from inside a handler. From your own threads, use Post().
//
// Strings are UTF-8 (std::string). Utf8(L"...") converts from wide strings.
//
// MIT license (see LICENSE in the sdk folder; InfiniDesktop itself is GPL-3.0). Written by Claude Code (Anthropic).

#pragma once
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <charconv>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <deque>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace idp {

constexpr int ProtocolVersion = 1;
constexpr int MaxStateChars = 64 * 1024;   // saveState and linked messages
constexpr int MaxImageSide = 16384;        // pixels per side of a picture
constexpr uint32_t MaxJsonBytes = 4u * 1024 * 1024, MaxBinaryBytes = 64u * 1024 * 1024;

// Modifier keys in pointer, wheel, key and drop messages.
enum Modifiers : int { Shift = 1, Ctrl = 2, Alt = 4 };
// Text alignment (Align and VAlign).
enum Alignment : int { Leading = 0, Center = 1, Trailing = 2, Top = 0, Bottom = 2 };

// ─────────────────────────────────────────── UTF-8 ───────────────────────────────────────────

inline std::string Utf8(const std::wstring& s)
{
    if (s.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0, nullptr, nullptr);
    std::string out(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), &out[0], n, nullptr, nullptr);
    return out;
}

inline std::wstring Wide(const std::string& s)
{
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring out(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), &out[0], n);
    return out;
}

// ─────────────────────────────────────────── JSON ───────────────────────────────────────────
// Just enough JSON for the protocol: the host's messages are read into Json values; ours are written with JsonOut.

class Json
{
public:
    enum class Type { Null, Bool, Number, String, Array, Object };

    Type type = Type::Null;
    bool boolean = false;
    double number = 0;
    std::string string;
    std::vector<Json> items;        // an array's items, or an object's values
    std::vector<std::string> keys;  // an object's keys (same order as items)

    // A member of an object (nullptr if missing or not an object).
    const Json* Get(const char* key) const
    {
        if (type != Type::Object) return nullptr;
        for (size_t i = 0; i < keys.size(); i++) if (keys[i] == key) return &items[i];
        return nullptr;
    }
    std::string Str(const char* key) const { auto j = Get(key); return j && j->type == Type::String ? j->string : std::string(); }
    double Num(const char* key) const { auto j = Get(key); return j && j->type == Type::Number ? j->number : 0; }
    int Int(const char* key) const { return (int)Num(key); }
    bool Bool(const char* key) const { auto j = Get(key); return j && j->type == Type::Bool && j->boolean; }
    bool Has(const char* key) const { auto j = Get(key); return j && j->type != Type::Null; }
    std::vector<std::string> Strings(const char* key) const
    {
        std::vector<std::string> out;
        if (auto j = Get(key)) if (j->type == Type::Array) for (auto& i : j->items) if (i.type == Type::String) out.push_back(i.string);
        return out;
    }

    // Parses UTF-8 JSON; throws std::runtime_error if it isn't.
    static Json Parse(const char* text, size_t length)
    {
        Parser p{ text, text + length };
        Json j = p.Value(0);
        p.Space();
        if (p.at != p.end) p.Fail();
        return j;
    }

private:
    struct Parser
    {
        const char* at;
        const char* end;

        [[noreturn]] void Fail() { throw std::runtime_error("bad JSON"); }
        void Space() { while (at < end && (*at == ' ' || *at == '\t' || *at == '\r' || *at == '\n')) at++; }
        bool Take(char c) { Space(); if (at < end && *at == c) { at++; return true; } return false; }
        void Expect(char c) { if (!Take(c)) Fail(); }
        void Word(const char* w) { size_t n = strlen(w); if ((size_t)(end - at) < n || memcmp(at, w, n) != 0) Fail(); at += n; }

        Json Value(int depth)
        {
            if (depth > 64) Fail();
            Space();
            if (at >= end) Fail();
            Json j;
            char c = *at;
            if (c == '{')
            {
                at++;
                j.type = Type::Object;
                if (Take('}')) return j;
                do
                {
                    Space();
                    if (at >= end || *at != '"') Fail();
                    j.keys.push_back(String());
                    Expect(':');
                    j.items.push_back(Value(depth + 1));
                } while (Take(','));
                Expect('}');
            }
            else if (c == '[')
            {
                at++;
                j.type = Type::Array;
                if (Take(']')) return j;
                do j.items.push_back(Value(depth + 1)); while (Take(','));
                Expect(']');
            }
            else if (c == '"') { j.type = Type::String; j.string = String(); }
            else if (c == 't') { Word("true"); j.type = Type::Bool; j.boolean = true; }
            else if (c == 'f') { Word("false"); j.type = Type::Bool; }
            else if (c == 'n') { Word("null"); }
            else
            {
                const char* start = at;
                while (at < end && (strchr("+-.eE", *at) || (*at >= '0' && *at <= '9'))) at++;
                if (at == start) Fail();
                j.type = Type::Number;
                const char* from = *start == '+' ? start + 1 : start;
                auto r = std::from_chars(from, at, j.number);
                if (r.ec != std::errc() || r.ptr != at) Fail();
            }
            return j;
        }

        static void Append(std::string& s, uint32_t cp)
        {
            if (cp < 0x80) s += (char)cp;
            else if (cp < 0x800) { s += (char)(0xC0 | (cp >> 6)); s += (char)(0x80 | (cp & 0x3F)); }
            else if (cp < 0x10000) { s += (char)(0xE0 | (cp >> 12)); s += (char)(0x80 | ((cp >> 6) & 0x3F)); s += (char)(0x80 | (cp & 0x3F)); }
            else { s += (char)(0xF0 | (cp >> 18)); s += (char)(0x80 | ((cp >> 12) & 0x3F)); s += (char)(0x80 | ((cp >> 6) & 0x3F)); s += (char)(0x80 | (cp & 0x3F)); }
        }

        uint32_t Hex4()
        {
            if (end - at < 4) Fail();
            uint32_t v = 0;
            for (int i = 0; i < 4; i++)
            {
                char c = *at++;
                v <<= 4;
                if (c >= '0' && c <= '9') v |= c - '0';
                else if (c >= 'a' && c <= 'f') v |= c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') v |= c - 'A' + 10;
                else Fail();
            }
            return v;
        }

        std::string String()
        {
            at++; // the opening quote
            std::string s;
            while (true)
            {
                if (at >= end) Fail();
                char c = *at++;
                if (c == '"') return s;
                if (c != '\\') { s += c; continue; }
                if (at >= end) Fail();
                char e = *at++;
                switch (e)
                {
                    case '"': s += '"'; break;
                    case '\\': s += '\\'; break;
                    case '/': s += '/'; break;
                    case 'b': s += '\b'; break;
                    case 'f': s += '\f'; break;
                    case 'n': s += '\n'; break;
                    case 'r': s += '\r'; break;
                    case 't': s += '\t'; break;
                    case 'u':
                    {
                        uint32_t cp = Hex4();
                        if (cp >= 0xD800 && cp < 0xDC00 && end - at >= 6 && at[0] == '\\' && at[1] == 'u')
                        {
                            at += 2;
                            uint32_t low = Hex4();
                            if (low >= 0xDC00 && low < 0xE000) cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
                            else { Append(s, 0xFFFD); cp = low; }
                        }
                        Append(s, cp);
                        break;
                    }
                    default: Fail();
                }
            }
        }
    };
};

// Writes one JSON object, field by field. Fields with their default value (0, false, "") may be left out: the host
// reads a missing field as its default. Never write null for a number or a flag; the host refuses that message.
class JsonOut
{
public:
    JsonOut& Str(const char* key, const std::string& value) { Key(key); Quote(_s, value); return *this; }
    JsonOut& Num(const char* key, double value) { Key(key); Number(_s, value); return *this; }
    JsonOut& Int(const char* key, long long value) { Key(key); _s += std::to_string(value); return *this; }
    JsonOut& Bool(const char* key, bool value) { Key(key); _s += value ? "true" : "false"; return *this; }
    JsonOut& Raw(const char* key, const std::string& json) { Key(key); _s += json; return *this; }
    JsonOut& Strings(const char* key, const std::vector<std::string>& values)
    {
        Key(key);
        _s += '[';
        for (size_t i = 0; i < values.size(); i++) { if (i) _s += ','; Quote(_s, values[i]); }
        _s += ']';
        return *this;
    }
    std::string Done() const { return _s + "}"; }

    static void Quote(std::string& out, const std::string& s)
    {
        out += '"';
        for (unsigned char c : s)
        {
            switch (c)
            {
                case '"': out += "\\\""; break;
                case '\\': out += "\\\\"; break;
                case '\n': out += "\\n"; break;
                case '\r': out += "\\r"; break;
                case '\t': out += "\\t"; break;
                default:
                    if (c < 0x20) { char b[8]; snprintf(b, sizeof b, "\\u%04x", c); out += b; }
                    else out += (char)c; // UTF-8 passes through
            }
        }
        out += '"';
    }

    // Locale-independent: whole numbers without a fraction (so they read as integers), others shortest round-trip.
    static void Number(std::string& out, double v)
    {
        if (!(v == v) || v > 1e300 || v < -1e300) v = 0; // NaN and infinities aren't JSON
        if (v == (double)(long long)v && v > -9e15 && v < 9e15) { out += std::to_string((long long)v); return; }
        char b[32];
        auto r = std::to_chars(b, b + sizeof b, v);
        out.append(b, r.ptr);
    }

private:
    std::string _s = "{";
    void Key(const char* key) { if (_s.size() > 1) _s += ','; _s += '"'; _s += key; _s += "\":"; }
};

// ─────────────────────────────────────────── Display list ───────────────────────────────────────────

enum class DrawKind : int { FillRect = 0, StrokeRect = 1, FillRoundRect = 2, StrokeRoundRect = 3, Line = 4, Text = 5, Image = 6 };

// A styled span inside a Text op: characters [Start, Start + Length) of the text (UTF-16 positions, as the host counts).
struct TextRun
{
    int Start = 0, Length = 0;
    bool Bold = false, Italic = false, Mono = false, Underline = false, Strike = false;
    uint32_t Color = 0;    // 0 = the block's
    float FontSize = 0;    // 0 = the block's
};

// One drawing primitive, in the window's DIPs (1/96 inch) with (0,0) at its top-left. Colors are 0xAARRGGBB.
struct DrawOp
{
    DrawKind Kind = DrawKind::FillRect;
    double X = 0, Y = 0, W = 0, H = 0;   // Line: from (X, Y) to (X + W, Y + H)
    uint32_t Color = 0;
    double Radius = 0, Thickness = 0;
    std::string Text;
    double FontSize = 0;
    bool Bold = false, Italic = false, Mono = false, Wrap = false;
    int Align = Leading, VAlign = Center;
    int ImageId = 0;
    double Opacity = 0;                  // Image: 0 = opaque
    std::vector<TextRun> Runs;

    void Write(std::string& out) const
    {
        JsonOut o;
        o.Int("Kind", (int)Kind).Num("X", X).Num("Y", Y).Num("W", W).Num("H", H);
        if (Color) o.Int("Color", Color);
        if (Radius) o.Num("Radius", Radius);
        if (Thickness) o.Num("Thickness", Thickness);
        if (!Text.empty()) o.Str("Text", Text);
        if (FontSize) o.Num("FontSize", FontSize);
        if (Bold) o.Bool("Bold", true);
        if (Align) o.Int("Align", Align);
        if (Wrap) o.Bool("Wrap", true);
        if (VAlign) o.Int("VAlign", VAlign);
        if (ImageId) o.Int("ImageId", ImageId);
        if (Opacity) o.Num("Opacity", Opacity);
        if (Italic) o.Bool("Italic", true);
        if (Mono) o.Bool("Mono", true);
        if (!Runs.empty())
        {
            std::string runs = "[";
            for (size_t i = 0; i < Runs.size(); i++)
            {
                const auto& r = Runs[i];
                JsonOut ro;
                ro.Int("Start", r.Start).Int("Length", r.Length);
                if (r.Bold) ro.Bool("Bold", true);
                if (r.Italic) ro.Bool("Italic", true);
                if (r.Mono) ro.Bool("Mono", true);
                if (r.Underline) ro.Bool("Underline", true);
                if (r.Strike) ro.Bool("Strike", true);
                if (r.Color) ro.Int("Color", r.Color);
                if (r.FontSize) ro.Num("FontSize", r.FontSize);
                if (i) runs += ',';
                runs += ro.Done();
            }
            o.Raw("Runs", runs + "]");
        }
        out += o.Done();
    }
};

using Ops = std::vector<DrawOp>;

inline DrawOp Rect(double x, double y, double w, double h, uint32_t color)
{
    DrawOp d; d.Kind = DrawKind::FillRect; d.X = x; d.Y = y; d.W = w; d.H = h; d.Color = color; return d;
}
inline DrawOp RoundRect(double x, double y, double w, double h, double radius, uint32_t color)
{
    DrawOp d = Rect(x, y, w, h, color); d.Kind = DrawKind::FillRoundRect; d.Radius = radius; return d;
}
// An outline; with a radius, rounded.
inline DrawOp Outline(double x, double y, double w, double h, double radius, uint32_t color, double thickness = 1)
{
    DrawOp d = Rect(x, y, w, h, color);
    d.Kind = radius > 0 ? DrawKind::StrokeRoundRect : DrawKind::StrokeRect; d.Radius = radius; d.Thickness = thickness;
    return d;
}
inline DrawOp Line(double x0, double y0, double x1, double y1, uint32_t color, double thickness = 1)
{
    DrawOp d = Rect(x0, y0, x1 - x0, y1 - y0, color); d.Kind = DrawKind::Line; d.Thickness = thickness; return d;
}
// Text in Segoe UI (Consolas with mono), laid out in the rectangle. Without wrap: one line, cut with "…".
inline DrawOp Label(const std::string& text, double x, double y, double w, double h, double size, uint32_t color,
                    bool bold = false, int align = Leading, int valign = Center, bool wrap = false)
{
    DrawOp d = Rect(x, y, w, h, color);
    d.Kind = DrawKind::Text; d.Text = text; d.FontSize = size; d.Bold = bold; d.Align = align; d.VAlign = valign; d.Wrap = wrap;
    return d;
}
// A picture (from StoreImage or a SharedPicture), stretched into the rectangle.
inline DrawOp Picture(int imageId, double x, double y, double w, double h, double opacity = 1)
{
    DrawOp d = Rect(x, y, w, h, 0); d.Kind = DrawKind::Image; d.ImageId = imageId; d.Opacity = opacity >= 1 ? 0 : opacity;
    return d;
}

// ─────────────────────────────────────────── The pipe ───────────────────────────────────────────

namespace detail {

// One message: its JSON and (rarely) a binary tail.
struct Frame { std::string json; std::vector<uint8_t> binary; };

// The connection to InfiniDesktop: a named pipe, opened overlapped. (On a synchronous handle Windows runs reads and
// writes one at a time, so the reader thread's waiting read would hold up every send.)
class Pipe
{
public:
    ~Pipe() { Close(); }

    bool Connect(const std::string& name, DWORD timeoutMs = 5000)
    {
        std::wstring path = L"\\\\.\\pipe\\" + Wide(name);
        DWORD waited = 0;
        while (true)
        {
            _h = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
            if (_h != INVALID_HANDLE_VALUE) break;
            if (GetLastError() != ERROR_PIPE_BUSY || waited >= timeoutMs) return false;
            WaitNamedPipeW(path.c_str(), 200);
            waited += 200;
        }
        _readEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        _writeEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        return true;
    }

    void Close()
    {
        if (_h != INVALID_HANDLE_VALUE) { CancelIoEx(_h, nullptr); CloseHandle(_h); _h = INVALID_HANDLE_VALUE; }
        if (_readEvent) { CloseHandle(_readEvent); _readEvent = nullptr; }
        if (_writeEvent) { CloseHandle(_writeEvent); _writeEvent = nullptr; }
    }

    // Stops a read waiting on the reader thread (used when exiting).
    void CancelRead() { if (_h != INVALID_HANDLE_VALUE) CancelIoEx(_h, nullptr); }

    // Any thread. False if the host has gone.
    bool Send(const std::string& json, const void* binary = nullptr, size_t binaryLength = 0)
    {
        if (json.size() > MaxJsonBytes || binaryLength > MaxBinaryBytes) throw std::length_error("message too large");
        uint8_t header[8];
        uint32_t j = (uint32_t)json.size(), b = (uint32_t)binaryLength;
        memcpy(header, &j, 4); memcpy(header + 4, &b, 4); // Windows is little-endian
        std::lock_guard<std::mutex> lock(_writeLock);
        return Write(header, 8) && Write(json.data(), json.size()) && (binaryLength == 0 || Write(binary, binaryLength));
    }

    // The reader thread only. False when the host has gone.
    bool Receive(Frame& f)
    {
        uint8_t header[8];
        if (!Read(header, 8)) return false;
        uint32_t j, b;
        memcpy(&j, header, 4); memcpy(&b, header + 4, 4);
        if (j == 0 || j > MaxJsonBytes || b > MaxBinaryBytes) return false;
        f.json.resize(j);
        f.binary.resize(b);
        return Read(&f.json[0], j) && (b == 0 || Read(f.binary.data(), b));
    }

private:
    HANDLE _h = INVALID_HANDLE_VALUE, _readEvent = nullptr, _writeEvent = nullptr;
    std::mutex _writeLock;

    bool Write(const void* data, size_t length)
    {
        auto p = (const uint8_t*)data;
        while (length > 0)
        {
            OVERLAPPED ov{};
            ov.hEvent = _writeEvent;
            DWORD chunk = (DWORD)(length > (1u << 20) ? (1u << 20) : length), done = 0;
            if (!WriteFile(_h, p, chunk, nullptr, &ov) && GetLastError() != ERROR_IO_PENDING) return false;
            if (!GetOverlappedResult(_h, &ov, &done, TRUE) || done == 0) return false;
            p += done; length -= done;
        }
        return true;
    }

    bool Read(void* data, size_t length)
    {
        auto p = (uint8_t*)data;
        while (length > 0)
        {
            OVERLAPPED ov{};
            ov.hEvent = _readEvent;
            DWORD chunk = (DWORD)(length > (1u << 20) ? (1u << 20) : length), done = 0;
            if (!ReadFile(_h, p, chunk, nullptr, &ov) && GetLastError() != ERROR_IO_PENDING) return false;
            if (!GetOverlappedResult(_h, &ov, &done, TRUE) || done == 0) return false;
            p += done; length -= done;
        }
        return true;
    }
};

} // namespace detail

// ─────────────────────────────────────────── Instances ───────────────────────────────────────────

class Plugin;

// One of the plugin's windows on the canvas. One process serves all of them (unless the manifest says
// "processPerInstance"), so keep per-window data per Instance: in Tag, or in a map keyed by Id.
class Instance
{
public:
    std::string Id;           // chosen by the host
    double Width = 0, Height = 0;
    double Scale = 1;         // device pixels per DIP: a picture Width·Scale pixels wide is sharp
    std::string State;        // what SaveState saved last (given back on attach), or ""
    bool Visible = true;      // false: not on screen (minimized, far off the view, canvas covered); stop animating
    bool Focused = false;
    bool Frameless = false;   // the user made it frameless: nothing is drawn around it
    std::shared_ptr<void> Tag; // your own data

    // Replaces what the host draws for this window. Send it only when the picture changes.
    void Present(const Ops& ops);
    // Saved in the desktop's layout file (up to 64K characters) and given back in State on the next attach.
    void SaveState(const std::string& state);
    void RequestResize(double width, double height);
    void RequestFocus();
    // Shown after the plugin's name in the title bar and the window lists ("page 3 of 12"); "" clears it.
    void SetTitle(const std::string& title);
    void SetFrameless(bool frameless);
    // Closes this window, as its ✕ would (it can be reopened).
    void Close();
    // While a button is down: drags these files out of the window (onto the canvas, or another plugin).
    void BeginDrag(const std::vector<std::string>& paths);

private:
    friend class Plugin;
    Plugin* _owner = nullptr;
};

struct PointerEvent
{
    std::string Kind;   // "down", "move", "up" or "leave"
    double X = 0, Y = 0; // in the window's DIPs
    int Button = 0;     // down/up: 1 left, 2 right (only with "rightClick" in plugin.json); 0 on move/leave
    int Modifiers = 0;  // Shift | Ctrl | Alt
    bool IsDown() const { return Kind == "down"; }
    bool IsMove() const { return Kind == "move"; }
    bool IsUp() const { return Kind == "up"; }
    bool IsLeave() const { return Kind == "leave"; }
};

// ─────────────────────────────────────────── Shared pictures ───────────────────────────────────────────

// A picture InfiniDesktop reads straight from this process's memory: for big or fast-changing pictures, which then
// don't travel through the pipe. Write premultiplied BGRA pixels (Stride bytes a row) between BeginWrite() and
// EndWrite(), and draw it with Picture(p.Id, ...) like a stored image. On another computer (through InfiniDesktop
// Agent) there's no shared memory; the same calls then send the whole picture instead (IsShared() is false).
class SharedPicture
{
public:
    int Id = 0, Width = 0, Height = 0;
    int Stride() const { return Width * 4; }
    bool IsShared() const { return _view != nullptr; }

    ~SharedPicture();
    SharedPicture(const SharedPicture&) = delete;
    SharedPicture& operator=(const SharedPicture&) = delete;

    // Copies a whole picture in (premultiplied BGRA, Stride() bytes a row) and says so. The usual way: draw into your
    // own buffer, then Write() it, so the picture is marked "being written" only for the copy.
    void Write(const void* bgra)
    {
        memcpy(BeginWrite(), bgra, (size_t)Stride() * Height);
        EndWrite();
    }

    // The pixels to write into directly (row y starts at BeginWrite() + y * Stride()). Keep it short: InfiniDesktop
    // doesn't show a picture while it's being written, so a picture written into most of the time hardly updates.
    uint8_t* BeginWrite()
    {
        if (!_view) return _fallback.data();
        auto seq = (volatile LONG64*)((uint8_t*)_view + 24);
        InterlockedExchange64(seq, ++_sequence * 2 - 1); // odd: being written
        return (uint8_t*)_view + HeaderBytes;
    }
    // Those pixels changed (width < 0: the whole picture).
    void EndWrite(int x = 0, int y = 0, int width = -1, int height = -1);

private:
    friend class Plugin;
    static constexpr int HeaderBytes = 64, Magic = 0x50534449; // "IDSP"
    SharedPicture(Plugin* owner, int id, int width, int height, bool shared);
    Plugin* _owner;
    HANDLE _map = nullptr;
    void* _view = nullptr;
    std::vector<uint8_t> _fallback;
    long long _sequence = 0;
};

// ─────────────────────────────────────────── The plugin ───────────────────────────────────────────

class Plugin
{
public:
    explicit Plugin(std::string name) : _name(std::move(name)) {}
    virtual ~Plugin() = default;

    const std::string& Name() const { return _name; }

    // Connects to InfiniDesktop (from "--pipe <name>") and runs until it says shutdown or goes away. Returns the exit code.
    int Run(int argc, char** argv)
    {
        std::string pipeName;
        for (int i = 1; i + 1 < argc; i++) if (strcmp(argv[i], "--pipe") == 0) pipeName = argv[i + 1];
        if (pipeName.empty())
        {
            fprintf(stderr, "%s is an InfiniDesktop plugin: InfiniDesktop starts it (with --pipe <name>).\n"
                            "To try it without InfiniDesktop: PluginHarness.exe <this plugin's folder>\n", _name.c_str());
            return 2;
        }
        if (!_pipe.Connect(pipeName)) { fprintf(stderr, "Couldn't connect to InfiniDesktop (error %lu)\n", GetLastError()); return 2; }
        Send(JsonOut().Str("Type", "hello").Int("Version", ProtocolVersion).Str("Name", _name).Done());
        std::thread reader([this] { ReadLoop(); });
        HandlerLoop();
        _pipe.CancelRead();
        reader.join();
        _pipe.Close();
        return 0;
    }

    // Ends Run() (after the current handler).
    void Exit() { { std::lock_guard<std::mutex> l(_queueLock); _exiting = true; } _queueChanged.notify_all(); }

    // Runs fn on the handler thread (from any thread).
    void Post(std::function<void()> fn)
    {
        { std::lock_guard<std::mutex> l(_queueLock); _queue.push_back(std::move(fn)); }
        _queueChanged.notify_all();
    }

    // Runs fn on the handler thread every intervalMs (first after one interval); returns an id for CancelTimer.
    int Every(int intervalMs, std::function<void()> fn) { return AddTimer(intervalMs, intervalMs, std::move(fn)); }
    // Runs fn once, after delayMs.
    int After(int delayMs, std::function<void()> fn) { return AddTimer(delayMs, 0, std::move(fn)); }
    void CancelTimer(int id)
    {
        std::lock_guard<std::mutex> l(_queueLock);
        for (size_t i = 0; i < _timers.size(); i++) if (_timers[i].id == id) { _timers.erase(_timers.begin() + i); break; }
    }

    // The windows currently attached (handler thread).
    const std::map<std::string, std::unique_ptr<Instance>>& Instances() const { return _instances; }

    // Uploads a picture (premultiplied BGRA, 4·width bytes a row); returns its id for Picture(). Ids are shared by all
    // windows of this plugin.
    int StoreImage(int width, int height, const void* bgra)
    {
        int id = ++_nextImage;
        ReplaceImage(id, width, height, bgra);
        return id;
    }
    // New pixels for a stored picture (the windows showing it update).
    void ReplaceImage(int id, int width, int height, const void* bgra)
    {
        if (width < 1 || height < 1 || width > MaxImageSide || height > MaxImageSide) throw std::invalid_argument("pictures are 1..16384 pixels per side");
        Send(JsonOut().Str("Type", "storeImage").Int("ImageId", id).Int("Width", width).Int("Height", height).Done(), bgra, (size_t)width * height * 4);
    }
    void ReleaseImage(int id) { Send(JsonOut().Str("Type", "releaseImage").Int("ImageId", id).Done()); }

    // A picture in shared memory (see SharedPicture).
    std::unique_ptr<SharedPicture> CreateSharedPicture(int width, int height)
    {
        if (width < 1 || height < 1 || width > MaxImageSide || height > MaxImageSide) throw std::invalid_argument("pictures are 1..16384 pixels per side");
        return std::unique_ptr<SharedPicture>(new SharedPicture(this, ++_nextImage, width, height, IsLocal()));
    }

    // Opens a file or folder the way a double-click would.
    void OpenFile(const std::string& path) { Send(JsonOut().Str("Type", "openFile").Str("Path", path).Done()); }
    // A line in InfiniDesktop's log.
    void Log(const std::string& text) { Send(JsonOut().Str("Type", "log").Str("Text", text).Done()); }

    // How big the host will draw this text, in DIPs (maxWidth 0: one line). Waits up to 2 s; {0, 0} if no answer.
    std::pair<double, double> MeasureText(const std::string& text, double fontSize, bool bold = false, double maxWidth = 0)
    {
        JsonOut o;
        o.Str("Type", "measureText").Str("Text", text).Num("FontSize", fontSize);
        if (bold) o.Bool("Bold", true);
        if (maxWidth > 0) o.Num("MaxWidth", maxWidth);
        Json answer;
        if (!Ask(o, answer)) return { 0, 0 };
        return { answer.Num("Width"), answer.Num("Height") };
    }

    // True when this plugin runs on the computer InfiniDesktop shows it on (not through InfiniDesktop Agent).
    static bool IsLocal() { return GetEnvironmentVariableW(L"INFINIDESKTOP_LINK", nullptr, 0) == 0; }

    // Sends a raw message (JSON object text, see docs/plugin-protocol.md) for anything this header doesn't wrap.
    void Send(const std::string& json, const void* binary = nullptr, size_t binaryLength = 0)
    {
        if (!_pipe.Send(json, binary, binaryLength)) Exit(); // the host has gone
    }

protected:
    // The handlers. Each runs on the handler thread.
    virtual void OnAttach(Instance&) {}       // a window became live: draw it (Present)
    virtual void OnDetach(Instance&) {}       // it's gone (closed, or its desktop unloaded)
    virtual void OnResize(Instance&) {}       // Width, Height or Scale changed: draw it again
    virtual void OnVisibility(Instance&) {}   // Visible changed
    virtual void OnPointer(Instance&, const PointerEvent&) {}
    virtual void OnWheel(Instance&, double /*x*/, double /*y*/, int /*delta: 120 a notch, + away from you*/, int /*modifiers*/) {}
    virtual void OnKey(Instance&, int /*virtualKey*/, bool /*down*/, int /*modifiers*/) {}
    virtual void OnChar(Instance&, const std::string& /*text*/) {}
    virtual void OnFocus(Instance&) {}        // Focused changed
    virtual void OnFrame(Instance&) {}        // Frameless changed
    virtual void OnDrop(Instance&, const std::vector<std::string>& /*paths*/, double /*x*/, double /*y*/, int /*modifiers*/) {}
    // Any other message from the host (newer messages, for example).
    virtual void OnMessage(Instance*, const Json&) {}

private:
    friend class Instance;
    friend class SharedPicture;

    struct Timer { int id; std::chrono::steady_clock::time_point due; int periodMs; std::function<void()> fn; };
    struct Pending { bool done = false; Json answer; };

    std::string _name;
    detail::Pipe _pipe;
    std::map<std::string, std::unique_ptr<Instance>> _instances;
    std::mutex _queueLock;
    std::condition_variable _queueChanged;
    std::deque<std::function<void()>> _queue;
    std::vector<Timer> _timers;
    bool _exiting = false;
    int _nextTimer = 0;
    std::atomic<int> _nextImage{ 0 }, _nextRequest{ 0 };
    std::mutex _askLock;
    std::condition_variable _answered;
    std::map<int, Pending> _pending;

    int AddTimer(int firstMs, int periodMs, std::function<void()> fn)
    {
        std::lock_guard<std::mutex> l(_queueLock);
        int id = ++_nextTimer;
        _timers.push_back({ id, std::chrono::steady_clock::now() + std::chrono::milliseconds(firstMs < 0 ? 0 : firstMs), periodMs, std::move(fn) });
        _queueChanged.notify_all();
        return id;
    }

    bool Ask(JsonOut& message, Json& answer)
    {
        int id = ++_nextRequest;
        { std::lock_guard<std::mutex> l(_askLock); _pending[id]; }
        Send(message.Int("RequestId", id).Done());
        std::unique_lock<std::mutex> l(_askLock);
        bool ok = _answered.wait_for(l, std::chrono::seconds(2), [&] { return _pending[id].done; });
        if (ok) answer = std::move(_pending[id].answer);
        _pending.erase(id);
        return ok;
    }

    void HandlerLoop()
    {
        while (true)
        {
            std::function<void()> work;
            {
                std::unique_lock<std::mutex> l(_queueLock);
                while (true)
                {
                    if (_exiting) return;
                    if (!_queue.empty()) { work = std::move(_queue.front()); _queue.pop_front(); break; }
                    auto now = std::chrono::steady_clock::now();
                    size_t next = _timers.size();
                    for (size_t i = 0; i < _timers.size(); i++) if (next == _timers.size() || _timers[i].due < _timers[next].due) next = i;
                    if (next < _timers.size() && _timers[next].due <= now)
                    {
                        Timer& t = _timers[next];
                        work = t.fn;
                        if (t.periodMs > 0)
                        {
                            t.due += std::chrono::milliseconds(t.periodMs);
                            if (t.due < now) t.due = now + std::chrono::milliseconds(t.periodMs); // fell behind: don't run a burst
                        }
                        else _timers.erase(_timers.begin() + next);
                        break;
                    }
                    if (next < _timers.size()) _queueChanged.wait_until(l, _timers[next].due);
                    else _queueChanged.wait(l);
                }
            }
            try { work(); }
            catch (const std::exception& e) { Log(_name + ": a handler failed: " + e.what()); }
        }
    }

    void ReadLoop()
    {
        detail::Frame f;
        while (_pipe.Receive(f))
        {
            Json m;
            try { m = Json::Parse(f.json.data(), f.json.size()); }
            catch (const std::exception&) { continue; }
            std::string type = m.Str("Type");
            if (type == "measured")
            {
                std::lock_guard<std::mutex> l(_askLock);
                auto it = _pending.find(m.Int("RequestId"));
                if (it != _pending.end()) { it->second.answer = m; it->second.done = true; _answered.notify_all(); }
                continue;
            }
            if (type == "shutdown") break;
            auto message = std::make_shared<Json>(std::move(m));
            Post([this, message] { Dispatch(*message); });
        }
        Exit(); // the host said shutdown, or has gone: don't linger
    }

    void Dispatch(const Json& m)
    {
        std::string type = m.Str("Type"), id = m.Str("Instance");
        Instance* w = nullptr;
        auto it = _instances.find(id);
        if (it != _instances.end()) w = it->second.get();
        if (type == "attach")
        {
            if (!w)
            {
                auto created = std::unique_ptr<Instance>(new Instance());
                created->Id = id;
                created->_owner = this;
                w = created.get();
                _instances[id] = std::move(created);
            }
            w->Width = m.Num("Width"); w->Height = m.Num("Height");
            w->Scale = m.Num("Scale") > 0 ? m.Num("Scale") : 1;
            w->State = m.Str("State");
            OnAttach(*w);
            return;
        }
        if (!w && !id.empty()) return; // a window we don't know (any more)
        if (type == "detach") { OnDetach(*w); _instances.erase(id); }
        else if (type == "resize") { w->Width = m.Num("Width"); w->Height = m.Num("Height"); if (m.Num("Scale") > 0) w->Scale = m.Num("Scale"); OnResize(*w); }
        else if (type == "visibility") { w->Visible = m.Bool("Flag"); OnVisibility(*w); }
        else if (type == "pointer")
        {
            PointerEvent e;
            e.Kind = m.Str("Kind"); e.X = m.Num("X"); e.Y = m.Num("Y"); e.Button = m.Int("Code"); e.Modifiers = m.Int("Modifiers");
            OnPointer(*w, e);
        }
        else if (type == "wheel") OnWheel(*w, m.Num("X"), m.Num("Y"), m.Int("Delta"), m.Int("Modifiers"));
        else if (type == "key") OnKey(*w, m.Int("Code"), m.Bool("Flag"), m.Int("Modifiers"));
        else if (type == "char") OnChar(*w, m.Str("Text"));
        else if (type == "focus") { w->Focused = m.Bool("Flag"); OnFocus(*w); }
        else if (type == "frame") { w->Frameless = m.Bool("Flag"); OnFrame(*w); }
        else if (type == "drop") OnDrop(*w, m.Strings("Paths"), m.Num("X"), m.Num("Y"), m.Int("Modifiers"));
        else OnMessage(w, m);
    }
};

// ─────────────────────────────────────────── Out-of-line bits ───────────────────────────────────────────

inline void Instance::Present(const Ops& ops)
{
    std::string list = "[";
    for (size_t i = 0; i < ops.size(); i++) { if (i) list += ','; ops[i].Write(list); }
    list += ']';
    _owner->Send(JsonOut().Str("Type", "present").Str("Instance", Id).Raw("Ops", list).Done());
}

inline void Instance::SaveState(const std::string& state)
{
    if (state.size() > (size_t)MaxStateChars * 3 || Wide(state).size() > (size_t)MaxStateChars) throw std::length_error("state is limited to 64K characters");
    State = state;
    _owner->Send(JsonOut().Str("Type", "saveState").Str("Instance", Id).Str("State", state).Done());
}

inline void Instance::RequestResize(double width, double height)
{
    _owner->Send(JsonOut().Str("Type", "requestResize").Str("Instance", Id).Num("Width", width).Num("Height", height).Done());
}

inline void Instance::RequestFocus() { _owner->Send(JsonOut().Str("Type", "requestFocus").Str("Instance", Id).Done()); }

inline void Instance::SetTitle(const std::string& title)
{
    _owner->Send(JsonOut().Str("Type", "setTitle").Str("Instance", Id).Str("Text", title).Done());
}

inline void Instance::SetFrameless(bool frameless)
{
    _owner->Send(JsonOut().Str("Type", "setFrameless").Str("Instance", Id).Bool("Flag", frameless).Done());
}

inline void Instance::Close() { _owner->Send(JsonOut().Str("Type", "requestClose").Str("Instance", Id).Done()); }

inline void Instance::BeginDrag(const std::vector<std::string>& paths)
{
    _owner->Send(JsonOut().Str("Type", "beginDrag").Str("Instance", Id).Strings("Paths", paths).Done());
}

inline SharedPicture::SharedPicture(Plugin* owner, int id, int width, int height, bool shared)
    : Id(id), Width(width), Height(height), _owner(owner)
{
    if (shared)
    {
        char name[128];
        snprintf(name, sizeof name, "Local\\InfiniDesktop.Picture.%lu.%d.%08lx%08lx", GetCurrentProcessId(), id,
                 (unsigned long)GetTickCount64(), (unsigned long)((uintptr_t)this ^ (uintptr_t)rand()));
        unsigned long long size = HeaderBytes + (unsigned long long)Stride() * height;
        _map = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, (DWORD)(size >> 32), (DWORD)size, Wide(name).c_str());
        if (_map) _view = MapViewOfFile(_map, FILE_MAP_ALL_ACCESS, 0, 0, 0);
        if (_view)
        {
            int32_t header[5] = { Magic, 1, width, height, Stride() };
            memcpy(_view, header, sizeof header);
            _owner->Send(JsonOut().Str("Type", "sharePicture").Int("ImageId", id).Int("Width", width).Int("Height", height).Str("Text", name).Done());
            return;
        }
        if (_map) { CloseHandle(_map); _map = nullptr; }
    }
    _fallback.assign((size_t)width * height * 4, 0); // another computer (or no memory): sent instead
}

inline void SharedPicture::EndWrite(int x, int y, int width, int height)
{
    if (!_view)
    {
        _owner->ReplaceImage(Id, Width, Height, _fallback.data()); // the same id as a stored picture
        return;
    }
    auto seq = (volatile LONG64*)((uint8_t*)_view + 24);
    InterlockedExchange64(seq, _sequence * 2); // even: done (a full barrier, so the pixels are written before it)
    if (width < 0) { x = 0; y = 0; width = Width; height = Height; }
    _owner->Send(JsonOut().Str("Type", "pictureChanged").Int("ImageId", Id).Num("X", x).Num("Y", y).Num("Width", width).Num("Height", height).Done());
}

inline SharedPicture::~SharedPicture()
{
    _owner->ReleaseImage(Id);
    if (_view) UnmapViewOfFile(_view);
    if (_map) CloseHandle(_map);
}

} // namespace idp
