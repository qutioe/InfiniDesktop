using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;

namespace VncViewer
{
    internal sealed class RfbException : Exception
    {
        public RfbException(string message) : base(message) { }
        /// <summary>The server said the password was wrong.</summary>
        public bool AuthFailed;
        /// <summary>A password was needed and none was given.</summary>
        public bool NeedsPassword;
    }

    /// <summary>
    /// A VNC (RFB 3.3 / 3.7 / 3.8) client: the handshake with VNC password authentication, the remote screen kept as
    /// BGRA pixels (Raw, CopyRect, Hextile and ZRLE updates, and size changes), and mouse and keys sent back.
    /// Thread use: <see cref="Handshake"/>, then <see cref="Run"/> on a reader thread; the rest from any thread.
    /// </summary>
    internal sealed class RfbClient : IDisposable
    {
        private readonly Stream _stream;
        private readonly BufferedStream _in;
        private readonly object _writeLock = new object();
        private readonly object _frameLock = new object();
        private TcpClient _client;
        private byte[] _frame;
        private volatile bool _disposed;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public string Name { get; private set; }

        /// <summary>The part of the screen updates are asked for (x, y, w, h), or null for all of it.</summary>
        public int[] Region { get; set; }

        /// <summary>While true, no more updates are asked for (the view isn't shown). <see cref="Resume"/> ends it.</summary>
        public volatile bool Paused;

        /// <summary>Reader thread: (x, y, w, h) of the screen changed.</summary>
        public event Action<int, int, int, int> Updated;
        /// <summary>Reader thread: the remote screen changed size (<see cref="Width"/>, <see cref="Height"/>).</summary>
        public event Action Resized;
        /// <summary>Reader thread: the connection ended, with why.</summary>
        public event Action<string> Closed;

        public RfbClient(Stream stream)
        {
            _stream = stream;
            _in = new BufferedStream(stream, 1 << 16);
        }

        public static RfbClient Connect(string host, int port, int timeoutMs)
        {
            var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
            var connect = client.BeginConnect(host, port, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(timeoutMs)) { client.Close(); throw new RfbException($"{host}:{port} didn't answer"); }
            try { client.EndConnect(connect); }
            catch (SocketException ex) { client.Close(); throw new RfbException($"{host}:{port}: {ex.Message}"); }
            client.ReceiveTimeout = 10000; // until the opening exchange is done: something that accepts and says nothing isn't a VNC server
            client.Client.IOControl(IOControlCode.KeepAliveValues, KeepAlive(on: 1, idleMs: 30000, everyMs: 5000), null); // notices a computer that went to sleep
            return new RfbClient(client.GetStream()) { _client = client };
        }

        private static byte[] KeepAlive(uint on, uint idleMs, uint everyMs)
        {
            var b = new byte[12];
            BitConverter.GetBytes(on).CopyTo(b, 0); BitConverter.GetBytes(idleMs).CopyTo(b, 4); BitConverter.GetBytes(everyMs).CopyTo(b, 8);
            return b;
        }

        // ───────────────────────── Handshake ─────────────────────────

        /// <summary>Version, security, init. <paramref name="password"/> is asked only if the server wants one (null: none given).</summary>
        public void Handshake(Func<string> password)
        {
            try { Exchange(password); }
            catch (IOException ex) when ((ex.InnerException as SocketException)?.SocketErrorCode == SocketError.TimedOut) { throw new RfbException("It accepted the connection, but didn't answer."); }
            if (_client != null) _client.ReceiveTimeout = 0;
        }

        private void Exchange(Func<string> password)
        {
            string version = Encoding.ASCII.GetString(ReadBytes(12));
            if (!version.StartsWith("RFB ") || version.Length < 11 || !int.TryParse(version.Substring(4, 3), out int major) || !int.TryParse(version.Substring(8, 3), out int minor))
                throw new RfbException("That isn't a VNC server");
            int use = major > 3 || minor >= 8 ? 8 : minor >= 7 ? 7 : 3;
            Write(Encoding.ASCII.GetBytes($"RFB 003.00{use}\n"));

            int security;
            if (use >= 7)
            {
                int n = ReadByte();
                if (n == 0) throw new RfbException(ReadReason());
                var types = ReadBytes(n);
                if (Array.IndexOf(types, (byte)2) >= 0) security = 2;      // VNC password
                else if (Array.IndexOf(types, (byte)1) >= 0) security = 1; // none
                else throw new RfbException($"The server wants a login this viewer doesn't know (types {string.Join(", ", types)})");
                Write(new[] { (byte)security });
            }
            else
            {
                security = (int)ReadU32();
                if (security == 0) throw new RfbException(ReadReason());
                if (security != 1 && security != 2) throw new RfbException($"The server wants a login this viewer doesn't know (type {security})");
            }

            if (security == 2)
            {
                var challenge = ReadBytes(16);
                string pw = password?.Invoke();
                if (pw == null) throw new RfbException("A password is needed") { NeedsPassword = true };
                Write(VncDes.Response(challenge, pw));
            }
            if (security == 2 || use >= 8)
            {
                uint result = ReadU32();
                if (result != 0)
                {
                    string reason = use >= 8 ? ReadReason() : "";
                    throw new RfbException(string.IsNullOrWhiteSpace(reason) ? "Wrong password" : reason) { AuthFailed = security == 2 };
                }
            }

            Write(new byte[] { 1 }); // ClientInit: shared, so other viewers stay connected
            Width = ReadU16();
            Height = ReadU16();
            if (Width < 1 || Height < 1 || Width > 16384 || Height > 16384) throw new RfbException("A bad screen size");
            ReadBytes(16); // its pixel format: we set our own
            int nameLength = (int)ReadU32();
            if (nameLength < 0 || nameLength > 4096) throw new RfbException("Bad server name");
            Name = Encoding.UTF8.GetString(ReadBytes(nameLength));
            lock (_frameLock) _frame = new byte[Width * Height * 4];

            // 32 bits per pixel, little-endian, R<<16 | G<<8 | B: the bytes arrive as B, G, R, x.
            Write(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
            var encodings = new[] { 16 /* ZRLE */, 1 /* CopyRect */, 5 /* Hextile */, 0 /* Raw */, -223 /* DesktopSize */, -224 /* LastRect */ };
            var msg = new byte[4 + 4 * encodings.Length];
            msg[0] = 2;
            msg[2] = (byte)(encodings.Length >> 8); msg[3] = (byte)encodings.Length;
            for (int i = 0; i < encodings.Length; i++) PutS32(msg, 4 + 4 * i, encodings[i]);
            Write(msg);
        }

        // ───────────────────────── Reading ─────────────────────────

        /// <summary>Reads the server's messages until the connection ends (call on a thread of its own).</summary>
        public void Run()
        {
            string why = "The connection was closed";
            try
            {
                RequestUpdate(false);
                while (!_disposed)
                {
                    int type = ReadByte();
                    switch (type)
                    {
                        case 0: ReadUpdate(); if (!Paused) RequestUpdate(true); break;
                        case 1: ReadByte(); ReadU16(); ReadBytes(ReadU16() * 6); break; // colour map: not used in true colour
                        case 2: break;                                                    // bell
                        case 3:                                                           // its clipboard: not used
                            ReadBytes(3);
                            uint len = ReadU32();
                            if (len > 16 * 1024 * 1024) throw new RfbException("Clipboard text too long");
                            ReadBytes((int)len);
                            break;
                        default: throw new RfbException($"The server sent something this viewer doesn't know ({type})");
                    }
                }
            }
            catch (RfbException ex) { why = ex.Message; }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is SocketException) { }
            catch (Exception ex) { why = "The server sent something damaged (" + ex.Message + ")"; } // e.g. bad compressed data
            if (!_disposed) Closed?.Invoke(why);
        }

        private void ReadUpdate()
        {
            ReadByte();
            int count = ReadU16();
            for (int i = 0; i < count; i++)
            {
                int x = ReadU16(), y = ReadU16(), w = ReadU16(), h = ReadU16();
                int encoding = ReadS32();
                if (encoding == -224) return; // LastRect
                if (encoding == -223) { ResizeFrame(w, h); continue; }
                if (x + w > Width || y + h > Height) throw new RfbException("An update outside the screen");
                switch (encoding)
                {
                    case 0: ReadRaw(x, y, w, h); break;
                    case 1: ReadCopyRect(x, y, w, h); break;
                    case 5: ReadHextile(x, y, w, h); break;
                    case 16: ReadZrle(x, y, w, h); break;
                    default: throw new RfbException($"An update in an encoding this viewer didn't ask for ({encoding})");
                }
                if (w > 0 && h > 0) Updated?.Invoke(x, y, w, h);
            }
        }

        private void ResizeFrame(int w, int h)
        {
            if (w < 1 || h < 1 || w > 16384 || h > 16384) throw new RfbException("A bad screen size");
            lock (_frameLock) { Width = w; Height = h; _frame = new byte[w * h * 4]; }
            Resized?.Invoke();
        }

        private void ReadRaw(int x, int y, int w, int h)
        {
            var row = new byte[w * 4];
            for (int r = 0; r < h; r++)
            {
                ReadInto(row, row.Length);
                for (int i = 3; i < row.Length; i += 4) row[i] = 255;
                lock (_frameLock) Buffer.BlockCopy(row, 0, _frame, ((y + r) * Width + x) * 4, row.Length);
            }
        }

        private void ReadCopyRect(int x, int y, int w, int h)
        {
            int sx = ReadU16(), sy = ReadU16();
            if (sx + w > Width || sy + h > Height) throw new RfbException("A copy from outside the screen");
            lock (_frameLock)
            {
                var temp = new byte[w * h * 4];
                for (int r = 0; r < h; r++) Buffer.BlockCopy(_frame, ((sy + r) * Width + sx) * 4, temp, r * w * 4, w * 4);
                for (int r = 0; r < h; r++) Buffer.BlockCopy(temp, r * w * 4, _frame, ((y + r) * Width + x) * 4, w * 4);
            }
        }

        private void ReadHextile(int x, int y, int w, int h)
        {
            uint bg = 0xFF000000, fg = 0xFFFFFFFF;
            var tile = new uint[16 * 16];
            for (int ty = y; ty < y + h; ty += 16)
                for (int tx = x; tx < x + w; tx += 16)
                {
                    int tw = Math.Min(16, x + w - tx), th = Math.Min(16, y + h - ty);
                    int sub = ReadByte();
                    if ((sub & 1) != 0)
                    {
                        for (int i = 0; i < tw * th; i++) tile[i] = ReadPixel();
                    }
                    else
                    {
                        if ((sub & 2) != 0) bg = ReadPixel();
                        for (int i = 0; i < tw * th; i++) tile[i] = bg;
                        if ((sub & 4) != 0) fg = ReadPixel();
                        if ((sub & 8) != 0)
                        {
                            int n = ReadByte();
                            for (int s = 0; s < n; s++)
                            {
                                uint color = (sub & 16) != 0 ? ReadPixel() : fg;
                                int xy = ReadByte(), wh = ReadByte();
                                int rx = xy >> 4, ry = xy & 15, rw = (wh >> 4) + 1, rh = (wh & 15) + 1;
                                for (int yy = ry; yy < Math.Min(th, ry + rh); yy++)
                                    for (int xx = rx; xx < Math.Min(tw, rx + rw); xx++) tile[yy * tw + xx] = color;
                            }
                        }
                    }
                    PutTile(tile, tx, ty, tw, th);
                }
        }

        // ── ZRLE: one zlib stream for the whole connection, in length-prefixed pieces ──

        private FeedStream _zFeed;
        private DeflateStream _zIn;
        private readonly byte[] _zOne = new byte[1];

        private void ReadZrle(int x, int y, int w, int h)
        {
            uint length = ReadU32();
            if (length > 64 * 1024 * 1024) throw new RfbException("ZRLE data too long");
            var data = ReadBytes((int)length);
            if (_zFeed == null)
            {
                // The zlib stream starts with a 2-byte header; DeflateStream wants the raw deflate data after it.
                if (data.Length < 2) throw new RfbException("Bad ZRLE data");
                _zFeed = new FeedStream();
                _zFeed.Append(data, 2, data.Length - 2);
                _zIn = new DeflateStream(_zFeed, CompressionMode.Decompress, leaveOpen: true);
            }
            else _zFeed.Append(data, 0, data.Length);

            var tile = new uint[64 * 64];
            for (int ty = y; ty < y + h; ty += 64)
                for (int tx = x; tx < x + w; tx += 64)
                {
                    int tw = Math.Min(64, x + w - tx), th = Math.Min(64, y + h - ty), n = tw * th;
                    int sub = ZByte();
                    if (sub == 0) for (int i = 0; i < n; i++) tile[i] = ZCPixel();
                    else if (sub == 1) { uint c = ZCPixel(); for (int i = 0; i < n; i++) tile[i] = c; }
                    else if (sub >= 2 && sub <= 16)
                    {
                        var palette = new uint[sub];
                        for (int i = 0; i < sub; i++) palette[i] = ZCPixel();
                        int bits = sub == 2 ? 1 : sub <= 4 ? 2 : 4, mask = (1 << bits) - 1;
                        for (int r = 0; r < th; r++)
                        {
                            int shift = 8, b = 0;
                            for (int c = 0; c < tw; c++)
                            {
                                if (shift == 8) { b = ZByte(); shift = 0; }
                                shift += bits;
                                int index = (b >> (8 - shift)) & mask;
                                if (index >= sub) throw new RfbException("Bad ZRLE palette index");
                                tile[r * tw + c] = palette[index];
                            }
                        }
                    }
                    else if (sub == 128)
                    {
                        for (int i = 0; i < n;)
                        {
                            uint c = ZCPixel();
                            int run = ZRunLength();
                            if (i + run > n) throw new RfbException("A ZRLE run past its tile");
                            for (int k = 0; k < run; k++) tile[i++] = c;
                        }
                    }
                    else if (sub >= 130)
                    {
                        int size = sub - 128;
                        var palette = new uint[size];
                        for (int i = 0; i < size; i++) palette[i] = ZCPixel();
                        for (int i = 0; i < n;)
                        {
                            int b = ZByte(), index = b & 127, run = (b & 128) != 0 ? ZRunLength() : 1;
                            if (index >= size || i + run > n) throw new RfbException("Bad ZRLE palette run");
                            for (int k = 0; k < run; k++) tile[i++] = palette[index];
                        }
                    }
                    else throw new RfbException($"Bad ZRLE tile ({sub})");
                    PutTile(tile, tx, ty, tw, th);
                }
        }

        private int ZByte()
        {
            if (_zIn.Read(_zOne, 0, 1) != 1) throw new RfbException("ZRLE data ended early");
            return _zOne[0];
        }

        private uint ZCPixel() => (uint)ZByte() | (uint)ZByte() << 8 | (uint)ZByte() << 16 | 0xFF000000; // B, G, R

        private int ZRunLength()
        {
            int length = 1, b;
            do { b = ZByte(); length += b; } while (b == 255);
            return length;
        }

        /// <summary>Hands out the bytes appended so far; 0 when they're used up (until more are appended).</summary>
        internal sealed class FeedStream : Stream
        {
            private readonly Queue<byte[]> _chunks = new Queue<byte[]>();
            private byte[] _current;
            private int _at;

            public void Append(byte[] data, int offset, int count)
            {
                if (count <= 0) return;
                var copy = new byte[count];
                Buffer.BlockCopy(data, offset, copy, 0, count);
                _chunks.Enqueue(copy);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                while (_current == null || _at >= _current.Length)
                {
                    if (_chunks.Count == 0) return 0;
                    _current = _chunks.Dequeue();
                    _at = 0;
                }
                int n = Math.Min(count, _current.Length - _at);
                Buffer.BlockCopy(_current, _at, buffer, offset, n);
                _at += n;
                return n;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private void PutTile(uint[] tile, int x, int y, int w, int h)
        {
            lock (_frameLock)
                for (int r = 0; r < h; r++)
                {
                    int at = ((y + r) * Width + x) * 4;
                    for (int c = 0; c < w; c++)
                    {
                        uint p = tile[r * w + c];
                        _frame[at++] = (byte)p; _frame[at++] = (byte)(p >> 8); _frame[at++] = (byte)(p >> 16); _frame[at++] = 255;
                    }
                }
        }

        /// <summary>Copies (x, y, w, h) of the screen into <paramref name="bgra"/> (w·h·4 bytes). Parts outside it stay black.</summary>
        /// <summary>Phase 25 (#54): screen pixels (x, y, w, h) to <paramref name="destination"/> (rows <paramref name="stride"/> bytes
        /// apart), as premultiplied BGRA: straight into a shared picture.</summary>
        public void CopyTo(int x, int y, int w, int h, IntPtr destination, int stride)
        {
            lock (_frameLock)
            {
                if (_frame == null) return;
                int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(Width, x + w), y1 = Math.Min(Height, y + h);
                if (x1 <= x0) return;
                for (int r = y0; r < y1; r++)
                    System.Runtime.InteropServices.Marshal.Copy(_frame, (r * Width + x0) * 4, destination + (r - y) * stride + (x0 - x) * 4, (x1 - x0) * 4);
            }
        }

        public void Copy(int x, int y, int w, int h, byte[] bgra)
        {
            Array.Clear(bgra, 0, bgra.Length);
            lock (_frameLock)
            {
                if (_frame == null) return;
                int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(Width, x + w), y1 = Math.Min(Height, y + h);
                for (int r = y0; r < y1; r++)
                    Buffer.BlockCopy(_frame, (r * Width + x0) * 4, bgra, ((r - y) * w + (x0 - x)) * 4, (x1 - x0) * 4);
            }
        }

        // ───────────────────────── Sending ─────────────────────────

        public void RequestUpdate(bool incremental)
        {
            var r = Region;
            int x = 0, y = 0, w = Width, h = Height;
            if (r != null && r.Length == 4)
            {
                x = Math.Max(0, Math.Min(Width - 1, r[0])); y = Math.Max(0, Math.Min(Height - 1, r[1]));
                w = Math.Max(1, Math.Min(Width - x, r[2])); h = Math.Max(1, Math.Min(Height - y, r[3]));
            }
            Write(new byte[] { 3, (byte)(incremental ? 1 : 0), (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y, (byte)(w >> 8), (byte)w, (byte)(h >> 8), (byte)h });
        }

        /// <summary>Shown again: the whole region, not just what changed.</summary>
        public void Resume() { Paused = false; RequestUpdate(false); }

        /// <summary>Button mask: 1 left, 2 middle, 4 right, 8 wheel up, 16 wheel down.</summary>
        public void SendPointer(int x, int y, int buttons)
        {
            x = Math.Max(0, Math.Min(Width - 1, x)); y = Math.Max(0, Math.Min(Height - 1, y));
            Write(new byte[] { 5, (byte)buttons, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y });
        }

        public void SendKey(uint keysym, bool down)
        {
            var m = new byte[8];
            m[0] = 4; m[1] = (byte)(down ? 1 : 0);
            PutS32(m, 4, (int)keysym);
            Write(m);
        }

        private void Write(byte[] data)
        {
            lock (_writeLock) { _stream.Write(data, 0, data.Length); _stream.Flush(); }
        }

        // ───────────────────────── Bytes ─────────────────────────

        private int ReadByte()
        {
            int b = _in.ReadByte();
            if (b < 0) throw new IOException("The connection was closed");
            return b;
        }

        private byte[] ReadBytes(int n)
        {
            var b = new byte[n];
            ReadInto(b, n);
            return b;
        }

        private void ReadInto(byte[] b, int n)
        {
            int at = 0;
            while (at < n)
            {
                int got = _in.Read(b, at, n - at);
                if (got <= 0) throw new IOException("The connection was closed");
                at += got;
            }
        }

        private int ReadU16() { int a = ReadByte(); return (a << 8) | ReadByte(); }
        private uint ReadU32() => (uint)ReadU16() << 16 | (uint)ReadU16();
        private int ReadS32() => (int)ReadU32();
        private uint ReadPixel()
        {
            uint b = (uint)ReadByte(), g = (uint)ReadByte(), r = (uint)ReadByte();
            ReadByte(); // the unused fourth byte
            return b | g << 8 | r << 16 | 0xFF000000;
        }

        private string ReadReason()
        {
            uint n = ReadU32();
            if (n > 64 * 1024) return "The server refused";
            return Encoding.UTF8.GetString(ReadBytes((int)n));
        }

        private static void PutS32(byte[] b, int at, int v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

        public void Dispose()
        {
            _disposed = true;
            try { _client?.Close(); } catch { }
            try { _stream.Dispose(); } catch { }
            _zIn?.Dispose();
        }
    }
}
