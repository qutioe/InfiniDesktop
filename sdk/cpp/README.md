# InfiniDesktop plugins in C++

One header, [InfiniDesktopPlugin.h](InfiniDesktopPlugin.h): C++17, Windows, no other libraries. It does the pipe, the
messages and the threads; you write the handlers. See [../README.md](../README.md) for what a plugin is and how to try
one.

```cpp
#include "InfiniDesktopPlugin.h"

struct Hello : idp::Plugin
{
    Hello() : Plugin("Hello") {}

    void OnAttach(idp::Instance& w) override { Draw(w); }
    void OnResize(idp::Instance& w) override { Draw(w); }

    void Draw(idp::Instance& w)
    {
        w.Present({
            idp::RoundRect(0, 0, w.Width, w.Height, 10, 0xFF202833),
            idp::Label("Hello", 0, 0, w.Width, w.Height, 24, 0xFFFFFFFF, true, idp::Center),
        });
    }
};

int main(int argc, char** argv) { return Hello().Run(argc, argv); }
```

## Building
```
g++ -std=c++17 -O2 -static hello.cpp -o Hello.exe                  (MinGW-w64)
cl /std:c++17 /EHsc /O2 /utf-8 hello.cpp /Fe:Hello.exe             (Visual Studio)
```
- With MinGW, `-static` puts the C++ runtime inside the exe; without it, the exe needs MinGW's DLLs next to it.
- A console program is fine: InfiniDesktop starts plugins without a console window.
- `examples\build.cmd` builds the examples with whichever compiler is on PATH.

## What's in it

**`idp::Plugin`** (derive from it):

| Handlers (override) | |
|---|---|
| `OnAttach(w)` | a window appeared: draw it. `w.State` holds what it saved last time. |
| `OnResize(w)` | `Width`, `Height` or `Scale` changed: draw it again |
| `OnVisibility(w)` | `w.Visible` changed: stop or restart animations |
| `OnPointer(w, e)` | `e.Kind` "down"/"move"/"up"/"leave", `e.X`, `e.Y`, `e.Button` (1 left, 2 right), `e.Modifiers` |
| `OnWheel`, `OnKey`, `OnChar`, `OnFocus`, `OnFrame`, `OnDrop` | the rest of the input |
| `OnDetach(w)` | the window is gone |
| `OnMessage(w, json)` | any other message (newer ones) |

| Calls | |
|---|---|
| `Every(ms, fn)`, `After(ms, fn)`, `CancelTimer(id)` | timers, run on the handler thread |
| `Post(fn)` | run something on the handler thread from your own thread |
| `StoreImage(w, h, bgra)` → id, `ReplaceImage`, `ReleaseImage` | pictures (premultiplied BGRA) |
| `CreateSharedPicture(w, h)` | a picture in shared memory: draw a frame into your own buffer, then `Write(pixels)`. (`BeginWrite()`/`EndWrite()` write in place, but keep that short: InfiniDesktop only shows the picture between writes.) |
| `MeasureText(text, size, bold, maxWidth)` | how big the host will draw a text (waits for the answer) |
| `OpenFile(path)`, `Log(text)`, `Exit()`, `Instances()` | |
| `Send(json)` | any message the header doesn't wrap ([protocol](../../docs/plugin-protocol.md)) |

**`idp::Instance`** (one per window): `Id`, `Width`, `Height`, `Scale`, `State`, `Visible`, `Focused`, `Frameless`,
`Tag` (your data, a `shared_ptr<void>`); `Present(ops)`, `SaveState(text)`, `SetTitle(text)`, `RequestResize`,
`RequestFocus`, `SetFrameless`, `Close`, `BeginDrag(paths)`.

**Display list** (`idp::Ops`): `Rect`, `RoundRect`, `Outline`, `Line`, `Label(text, x, y, w, h, size, color, bold,
align, valign, wrap)`, `Picture(id, x, y, w, h, opacity)`. Every field of a `DrawOp` can also be set directly
(`Italic`, `Mono`, `Runs` for styled spans).

**Threads.** Handlers and timers run on the thread that called `Run()`, one at a time: no locks needed for your own
data. A second thread reads the pipe. `MeasureText` waits for the host's answer, which that thread delivers, so it's
fine inside a handler.

**Strings** are UTF-8 `std::string`; `idp::Utf8(L"…")` and `idp::Wide("…")` convert.

## Not in the header (yet)
GPU textures (and `textureLost`), link speed tests (`echo`), opening other plugins (`openPlugin`) and sending them
data (`toLinked`/`linked`), `showWindowLive`, and `MeasureText` with styled runs. Send the ones that need no answer
with `Send()`; `hitTestText` can't be used (the header drops answers it didn't ask for). For all of them: the C# SDK.
The guide, [../GUIDE.md](../GUIDE.md), explains when each is worth it.
