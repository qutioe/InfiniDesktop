using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace InfiniDesktop.PluginSdk
{
    /// <summary>
    /// The plugin protocol, version 1 (docs/plugin-protocol.md; decisions A1–A4, B3, D4 in docs/phase5-plugin-decisions.md).
    ///
    /// Each message is one frame: <c>[int32 jsonLength][int32 binaryLength][UTF-8 JSON][binary]</c>, little-endian. The JSON
    /// is a <see cref="PluginMessage"/>; the binary tail carries image pixels (<see cref="Protocol.StoreImage"/>) and is
    /// empty otherwise. Plugins only ever see a named pipe (remote plugins too: the agent relays them).
    /// </summary>
    public static class Protocol
    {
        public const int Version = 1;
        public const int MaxJsonBytes = 4 * 1024 * 1024;
        public const int MaxBinaryBytes = 64 * 1024 * 1024;
        public const int MaxStateChars = 64 * 1024;   // D3

        // ── Host → plugin ──
        public const string Attach = "attach";         // Instance, Width, Height, Scale, State
        public const string Resize = "resize";         // Instance, Width, Height, Scale
        public const string Visibility = "visibility"; // Instance, Flag (visible)
        public const string Pointer = "pointer";       // Instance, Kind (down|move|up|leave), X, Y, Button, Modifiers
        public const string Wheel = "wheel";           // Instance, X, Y, Delta (120 per notch, + = away from the user), Modifiers
        public const string Key = "key";               // Instance, Code (virtual key), Flag (down), Modifiers
        public const string Char = "char";             // Instance, Text (typed characters)
        public const string Focus = "focus";           // Instance, Flag (focused)
        public const string Frame = "frame";           // Phase 39: Instance, Flag (true = frameless: nothing drawn around it)
        public const string Drop = "drop";             // Instance, X, Y, Paths, Modifiers — files dropped onto the instance
        public const string Detach = "detach";         // Instance — the instance was closed or its desktop unloaded
        public const string Measured = "measured";     // RequestId, Width, Height — reply to measureText
        /// <summary>Phase 15: Instance, State — sent by the plugin that opened this instance with a link (<see cref="ToLinked"/>).</summary>
        public const string Linked = "linked";
        public const string Shutdown = "shutdown";

        // ── Plugin → host ──
        public const string Hello = "hello";               // Version, Name
        public const string Present = "present";           // Instance, Ops — replaces what the host draws
        public const string StoreImage = "storeImage";     // ImageId, Width, Height + binary BGRA (premultiplied), stride = 4·Width
        public const string ReleaseImage = "releaseImage"; // ImageId
        public const string SaveState = "saveState";       // Instance, State (≤ 64K chars, saved in the desktop's layout file)
        public const string RequestResize = "requestResize"; // Instance, Width, Height
        public const string RequestFocus = "requestFocus"; // Instance
        public const string SetFrameless = "setFrameless"; // Phase 39: Instance, Flag — one of this plugin's windows frameless (true) or framed
        public const string RequestClose = "requestClose"; // Phase 39: Instance — close one of this plugin's windows (like its ✕; it can be reopened)
        public const string OpenFile = "openFile";         // Path — the host opens it like a double-click
        public const string BeginDrag = "beginDrag";       // Instance, Paths — start dragging files out (while a button is down)
        public const string MeasureText = "measureText";   // RequestId, Text, FontSize, Bold, MaxWidth (0 = no wrap); Phase 22: Runs, Italic, Mono
        /// <summary>Phase 22: RequestId, Text, FontSize, Bold, Italic, Mono, Runs, MaxWidth, X, Y — which character of the
        /// text, laid out as the host draws it, is at (X, Y). Answered with <see cref="Measured"/>: Index (−1 = none).</summary>
        public const string HitTestText = "hitTestText";
        /// <summary>
        /// Phase 25 (#54, shared memory): ImageId, Width, Height, Text (the name of a file mapping the plugin made, starting
        /// "Local\InfiniDesktop.Picture."). The mapping holds a 64-byte header (int32 magic 0x50534449, version 1, width,
        /// height, stride; int64 sequence at 24: odd while the plugin writes) and then the pixels (premultiplied BGRA).
        /// The id is used in Image ops like a stored image's. This computer's plugins only.
        /// </summary>
        public const string SharePicture = "sharePicture";
        /// <summary>Phase 25: ImageId, X, Y, Width, Height — those pixels of a shared picture changed.</summary>
        public const string PictureChanged = "pictureChanged";
        /// <summary>
        /// Phase 25 (#54, GPU texture): ImageId, Width, Height, Text ("handle0;handle1": two D3D11 textures, B8G8R8A8,
        /// premultiplied, made with the legacy shared flag). The plugin renders into one while the other is shown. This
        /// computer's plugins only.
        /// </summary>
        public const string ShareTexture = "shareTexture";
        /// <summary>Phase 25: ImageId, Index — that texture (0 or 1) now holds the newest frame (rendered and flushed).</summary>
        public const string TexturePresented = "texturePresented";
        /// <summary>Host → plugin, Phase 25: ImageId — InfiniDesktop can't show those textures any more (a graphics reset):
        /// make new ones and share them again.</summary>
        public const string TextureLost = "textureLost";
        public const string Log = "log";                   // Text
        /// <summary>
        /// Phase 15: Instance, Name (the plugin to open), State, Text (a link, or null). Opens another plugin next to this
        /// instance; honoured only right after the user pressed on it. In State, <c>{address}</c> and <c>{computer}</c>
        /// become the asking plugin's computer as InfiniDesktop reaches it (for a plugin from another computer, that one).
        /// </summary>
        public const string OpenPlugin = "openPlugin";
        /// <summary>Phase 15: Text (link), State — delivered as <see cref="Linked"/> to the instances opened with that link.</summary>
        public const string ToLinked = "toLinked";
        /// <summary>Phase 23 (#12): Instance, Text (a window handle, decimal). Asks InfiniDesktop to put a live picture of
        /// that window of this computer beside the instance; honoured only for a local plugin, right after a press on it.</summary>
        public const string ShowWindowLive = "showWindowLive";
        /// <summary>Phase 36 (#85): Instance, Text (at most <see cref="MaxTitleChars"/>): what the instance shows now, e.g. a
        /// file name or "page 3 of 12". InfiniDesktop shows it after the plugin's name in the window's title bar and the
        /// window lists. Empty text clears it. Older hosts ignore it.</summary>
        public const string SetTitle = "setTitle";
        public const int MaxTitleChars = 200;
        /// <summary>Link speed tests (e.g. a plugin on another computer measuring the route to InfiniDesktop): RequestId,
        /// Size (bytes wanted back), binary (bytes sent up, at most <see cref="MaxEchoChunk"/> per message), Flag (the last
        /// message of this request: answer now). The host answers with <see cref="Echoed"/>.</summary>
        public const string Echo = "echo";
        /// <summary>Host → plugin: RequestId, binary chunk (Size bytes in total, in chunks), Flag on the last one. Text set
        /// (and no data) if the host refused, e.g. over its echo allowance.</summary>
        public const string Echoed = "echoed";
        public const int MaxEchoChunk = 256 * 1024;
        /// <summary>Most bytes one echo request may ask for back.</summary>
        public const long MaxEchoSize = 64L * 1024 * 1024;
    }

    [Flags]
    public enum Modifiers { None = 0, Shift = 1, Ctrl = 2, Alt = 4 }

    /// <summary>One message, either direction. Fields a message type doesn't use are left out of the JSON.</summary>
    [DataContract]
    public sealed class PluginMessage
    {
        [DataMember(Order = 0)] public string Type;
        [DataMember(Order = 1, EmitDefaultValue = false)] public string Instance;
        [DataMember(Order = 2, EmitDefaultValue = false)] public int Version;
        [DataMember(Order = 3, EmitDefaultValue = false)] public string Name;
        [DataMember(Order = 4, EmitDefaultValue = false)] public double X;
        [DataMember(Order = 5, EmitDefaultValue = false)] public double Y;
        [DataMember(Order = 6, EmitDefaultValue = false)] public double Width;
        [DataMember(Order = 7, EmitDefaultValue = false)] public double Height;
        /// <summary>Device pixels per DIP.</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public double Scale;
        /// <summary>pointer: down | move | up | leave. log: unused.</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)] public string Kind;
        [DataMember(Order = 10, EmitDefaultValue = false)] public string Text;
        [DataMember(Order = 11, EmitDefaultValue = false)] public List<DrawOp> Ops;
        [DataMember(Order = 12, EmitDefaultValue = false)] public string State;
        [DataMember(Order = 13, EmitDefaultValue = false)] public List<string> Paths;
        [DataMember(Order = 14, EmitDefaultValue = false)] public string Path;
        /// <summary>key: virtual-key code. pointer: button (1 left, 2 right; 0 on move/leave).</summary>
        [DataMember(Order = 15, EmitDefaultValue = false)] public int Code;
        [DataMember(Order = 16, EmitDefaultValue = false)] public int Delta;
        [DataMember(Order = 17, EmitDefaultValue = false)] public Modifiers Modifiers;
        /// <summary>visibility: visible; key: down; focus: focused.</summary>
        [DataMember(Order = 18, EmitDefaultValue = false)] public bool Flag;
        [DataMember(Order = 19, EmitDefaultValue = false)] public int ImageId;
        [DataMember(Order = 20, EmitDefaultValue = false)] public int RequestId;
        [DataMember(Order = 21, EmitDefaultValue = false)] public double FontSize;
        [DataMember(Order = 22, EmitDefaultValue = false)] public bool Bold;
        [DataMember(Order = 23, EmitDefaultValue = false)] public double MaxWidth;
        /// <summary>Sender's Stopwatch timestamp (QueryPerformanceCounter; comparable across processes on one machine).</summary>
        [DataMember(Order = 24, EmitDefaultValue = false)] public long Sent;
        /// <summary>echo: bytes wanted back.</summary>
        [DataMember(Order = 25, EmitDefaultValue = false)] public long Size;
        /// <summary>Phase 22: measureText / hitTestText of styled text (as in <see cref="DrawOp.Runs"/>).</summary>
        [DataMember(Order = 26, EmitDefaultValue = false)] public List<TextRun> Runs;
        [DataMember(Order = 27, EmitDefaultValue = false)] public bool Italic;
        [DataMember(Order = 28, EmitDefaultValue = false)] public bool Mono;
        /// <summary>Phase 22: hitTestText's answer, a character index (−1 = not on the text).</summary>
        [DataMember(Order = 29, EmitDefaultValue = false)] public int Index; // 0 is left out, and reads back as 0

        /// <summary>The frame's binary tail (image pixels). Not part of the JSON.</summary>
        [IgnoreDataMember] public byte[] Payload;
    }

    public enum DrawKind { FillRect, StrokeRect, FillRoundRect, StrokeRoundRect, Line, Text, Image }

    /// <summary>
    /// A retained drawing primitive (A1), in instance DIPs with (0,0) at the instance's top-left (A3). Colors are 0xAARRGGBB.
    /// The host draws text itself with DirectWrite (A4: one style per block), so plugin text matches the desktop's.
    /// </summary>
    [DataContract]
    public sealed class DrawOp
    {
        [DataMember(Order = 0)] public DrawKind Kind;
        /// <summary>Line: from (X, Y) to (X + W, Y + H).</summary>
        [DataMember(Order = 1)] public float X, Y, W, H;
        [DataMember(Order = 2, EmitDefaultValue = false)] public uint Color;
        [DataMember(Order = 3, EmitDefaultValue = false)] public float Radius;
        [DataMember(Order = 4, EmitDefaultValue = false)] public float Thickness;
        [DataMember(Order = 5, EmitDefaultValue = false)] public string Text;
        [DataMember(Order = 6, EmitDefaultValue = false)] public float FontSize;
        [DataMember(Order = 7, EmitDefaultValue = false)] public bool Bold;
        /// <summary>Text: 0 leading, 1 center, 2 trailing.</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public int Align;
        /// <summary>Text: wrap onto several lines (otherwise one line, cut with "…").</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)] public bool Wrap;
        /// <summary>Text: vertical alignment, 0 top, 1 center, 2 bottom.</summary>
        [DataMember(Order = 10, EmitDefaultValue = false)] public int VAlign;
        /// <summary>Image: an id from <see cref="Protocol.StoreImage"/>; drawn stretched into the rectangle.</summary>
        [DataMember(Order = 11, EmitDefaultValue = false)] public int ImageId;
        /// <summary>Image: opacity 0..1 (0 = default, fully opaque).</summary>
        [DataMember(Order = 12, EmitDefaultValue = false)] public float Opacity;
        /// <summary>Text, Phase 22: styled spans inside the block (bold, italic, monospace, underline, colour). Hosts
        /// without it draw the block plainly.</summary>
        [DataMember(Order = 13, EmitDefaultValue = false)] public List<TextRun> Runs;
        /// <summary>Text, Phase 22: the whole block italic, or in the monospaced font (Consolas).</summary>
        [DataMember(Order = 14, EmitDefaultValue = false)] public bool Italic;
        [DataMember(Order = 15, EmitDefaultValue = false)] public bool Mono;

        public static DrawOp Rect(float x, float y, float w, float h, uint color) =>
            new DrawOp { Kind = DrawKind.FillRect, X = x, Y = y, W = w, H = h, Color = color };
        public static DrawOp RoundRect(float x, float y, float w, float h, float r, uint color) =>
            new DrawOp { Kind = DrawKind.FillRoundRect, X = x, Y = y, W = w, H = h, Radius = r, Color = color };
        public static DrawOp Outline(float x, float y, float w, float h, float r, uint color, float thickness = 1) =>
            new DrawOp { Kind = r > 0 ? DrawKind.StrokeRoundRect : DrawKind.StrokeRect, X = x, Y = y, W = w, H = h, Radius = r, Color = color, Thickness = thickness };
        public static DrawOp Line(float x0, float y0, float x1, float y1, uint color, float thickness = 1) =>
            new DrawOp { Kind = DrawKind.Line, X = x0, Y = y0, W = x1 - x0, H = y1 - y0, Color = color, Thickness = thickness };
        public static DrawOp Label(string text, float x, float y, float w, float h, float size, uint color, bool bold = false, int align = 0, int valign = 1, bool wrap = false) =>
            new DrawOp { Kind = DrawKind.Text, Text = text, X = x, Y = y, W = w, H = h, FontSize = size, Color = color, Bold = bold, Align = align, VAlign = valign, Wrap = wrap };
        public static DrawOp Picture(int imageId, float x, float y, float w, float h, float opacity = 1) =>
            new DrawOp { Kind = DrawKind.Image, ImageId = imageId, X = x, Y = y, W = w, H = h, Opacity = opacity >= 1 ? 0 : opacity };
        /// <summary>Phase 22: a wrapped block of styled text (top-aligned).</summary>
        public static DrawOp RichText(string text, IList<TextRun> runs, float x, float y, float w, float h, float size, uint color, bool bold = false, bool italic = false, bool mono = false, int align = 0) =>
            new DrawOp { Kind = DrawKind.Text, Text = text, Runs = runs == null || runs.Count == 0 ? null : new List<TextRun>(runs), X = x, Y = y, W = w, H = h, FontSize = size, Color = color,
                         Bold = bold, Italic = italic, Mono = mono, Align = align, VAlign = 0, Wrap = true };
    }

    /// <summary>Phase 22: a styled span of a text block: characters [Start, Start + Length).</summary>
    [DataContract]
    public sealed class TextRun
    {
        [DataMember(Order = 0)] public int Start;
        [DataMember(Order = 1)] public int Length;
        [DataMember(Order = 2, EmitDefaultValue = false)] public bool Bold;
        [DataMember(Order = 3, EmitDefaultValue = false)] public bool Italic;
        [DataMember(Order = 4, EmitDefaultValue = false)] public bool Mono;
        [DataMember(Order = 5, EmitDefaultValue = false)] public bool Underline;
        [DataMember(Order = 6, EmitDefaultValue = false)] public bool Strike;
        /// <summary>0xAARRGGBB; 0 = the block's colour.</summary>
        [DataMember(Order = 7, EmitDefaultValue = false)] public uint Color;
        /// <summary>Text size for this span; 0 = the block's.</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public float FontSize;
    }
}
