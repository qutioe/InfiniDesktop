using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace InfiniDesktop.PluginSdk
{
    /// <summary>
    /// Phase 25 (#54): a picture in memory InfiniDesktop reads directly, so large or fast-changing pictures (a remote screen,
    /// PDF pages) don't travel through the pipe. Write pixels (premultiplied BGRA, <see cref="Stride"/> bytes a row), then
    /// say which rectangle changed; draw it with <c>DrawOp.Picture(picture.Id, …)</c> like a stored image.
    ///
    /// On another computer (through InfiniDesktop Agent) there's no shared memory: the same calls then send the picture
    /// through the connection (<see cref="IsShared"/> false), so a plugin's code needn't change.
    /// </summary>
    public sealed class SharedPicture : IDisposable
    {
        private const int HeaderBytes = 64, Magic = 0x50534449; // "IDSP"
        private readonly PluginBase _owner;
        private readonly MemoryMappedFile _map;
        private readonly MemoryMappedViewAccessor _view;
        private readonly IntPtr _base;
        private readonly byte[] _fallback;
        private bool _stored, _disposed;
        private long _sequence;

        public int Id { get; }
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        /// <summary>True when InfiniDesktop reads the memory directly (this computer); false when it's sent instead.</summary>
        public bool IsShared => _map != null;

        internal unsafe SharedPicture(PluginBase owner, int id, int width, int height, bool shared)
        {
            _owner = owner; Id = id; Width = width; Height = height;
            if (!shared) { _fallback = new byte[(long)width * height * 4]; return; }
            string name = $@"Local\InfiniDesktop.Picture.{System.Diagnostics.Process.GetCurrentProcess().Id}.{id}.{Guid.NewGuid():N}";
            _map = MemoryMappedFile.CreateNew(name, HeaderBytes + (long)Stride * height, MemoryMappedFileAccess.ReadWrite);
            _view = _map.CreateViewAccessor();
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _base = (IntPtr)(p + _view.PointerOffset);
            Marshal.WriteInt32(_base, 0, Magic);
            Marshal.WriteInt32(_base, 4, 1);
            Marshal.WriteInt32(_base, 8, width);
            Marshal.WriteInt32(_base, 12, height);
            Marshal.WriteInt32(_base, 16, Stride);
            owner.SendMessage(new PluginMessage { Type = Protocol.SharePicture, ImageId = id, Width = width, Height = height, Text = name });
        }

        /// <summary>
        /// The pixels, to write into directly between <see cref="BeginWrite"/> and <see cref="EndWrite"/> (InfiniDesktop
        /// doesn't copy them out meanwhile). Row y starts at <c>Pixels + y * Stride</c>.
        /// </summary>
        public IntPtr BeginWrite()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SharedPicture));
            if (!IsShared) return IntPtr.Zero; // writes go through Write() instead
            Marshal.WriteInt64(_base, 24, Interlocked.Increment(ref _sequence) * 2 - 1); // odd: being written
            return _base + HeaderBytes;
        }

        /// <summary>Ends a write: those pixels changed (the whole picture if no rectangle).</summary>
        public void EndWrite(int x = 0, int y = 0, int width = -1, int height = -1)
        {
            if (_disposed || !IsShared) return;
            Thread.MemoryBarrier();
            Marshal.WriteInt64(_base, 24, _sequence * 2); // even: done
            Changed(x, y, width, height);
        }

        /// <summary>Copies <paramref name="bgra"/> (premultiplied, <paramref name="width"/>·4 bytes a row) to (x, y) and says so.</summary>
        public void Write(int x, int y, int width, int height, byte[] bgra)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SharedPicture));
            if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > Width || y + height > Height) throw new ArgumentOutOfRangeException(nameof(width), "The rectangle must be inside the picture.");
            if (bgra == null || bgra.LongLength < (long)width * height * 4) throw new ArgumentException("Expected width·height·4 bytes of BGRA", nameof(bgra));
            if (!IsShared)
            {
                for (int row = 0; row < height; row++) Buffer.BlockCopy(bgra, row * width * 4, _fallback, ((y + row) * Width + x) * 4, width * 4);
                Send();
                return;
            }
            var pixels = BeginWrite();
            for (int row = 0; row < height; row++) Marshal.Copy(bgra, row * width * 4, pixels + (y + row) * Stride + x * 4, width * 4);
            EndWrite(x, y, width, height);
        }

        /// <summary>The whole picture at once.</summary>
        public void Write(byte[] bgra) => Write(0, 0, Width, Height, bgra);

        private void Changed(int x, int y, int width, int height)
        {
            if (width < 0) { x = 0; y = 0; width = Width; height = Height; }
            _owner.SendMessage(new PluginMessage { Type = Protocol.PictureChanged, ImageId = Id, X = x, Y = y, Width = width, Height = height });
        }

        /// <summary>Fallback (another computer): the whole picture through the connection, as a stored image with this id.</summary>
        private void Send()
        {
            if (_stored) _owner.ReplaceImage(Id, Width, Height, _fallback);
            else { _owner.StoreImageWithId(Id, Width, Height, _fallback); _stored = true; }
        }

        public unsafe void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner.ReleaseImage(Id);
            if (_view != null)
            {
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
                _view.Dispose();
                _map.Dispose();
            }
        }
    }
}
