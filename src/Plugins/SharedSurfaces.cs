using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using InfiniDesktop.Shell;

namespace InfiniDesktop.Plugins
{
    /// <summary>
    /// Phase 25 (#54, docs/phase25-plugin-pictures-decisions.md): a plugin's picture in shared memory, opened read-only.
    /// The canvas copies it to the graphics card when it changed (only the changed rectangle), and skips a copy made
    /// while the plugin was writing (the header's sequence number is odd then, or changed during the copy).
    /// </summary>
    internal sealed class SharedPictureView : IDisposable
    {
        public const string NamePrefix = @"Local\InfiniDesktop.Picture.";
        private const int HeaderBytes = 64, Magic = 0x50534449;

        public readonly int Width, Height, Stride;
        private readonly MemoryMappedFile _map;
        private readonly MemoryMappedViewAccessor _view;
        private readonly IntPtr _base;
        public bool Disposed { get; private set; }

        /// <summary>Bumped when the plugin says pixels changed; <see cref="DirtySince"/> tells which.</summary>
        public long Version { get; private set; }
        private readonly (long version, int x, int y, int w, int h)[] _recent = new (long, int, int, int, int)[32];

        public long Bytes => (long)Stride * Height;
        public IntPtr Pixels => _base + HeaderBytes;
        public long Sequence => Marshal.ReadInt64(_base, 24);

        private unsafe SharedPictureView(MemoryMappedFile map, MemoryMappedViewAccessor view, int w, int h)
        {
            _map = map; _view = view; Width = w; Height = h; Stride = w * 4;
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _base = (IntPtr)(p + _view.PointerOffset);
        }

        /// <summary>Opens a plugin's mapping, checking its name, header and size. Null (with the reason) if it doesn't fit.</summary>
        public static SharedPictureView Open(string name, int width, int height, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(NamePrefix, StringComparison.Ordinal) || name.Length > 200) { error = "not an InfiniDesktop picture name"; return null; }
            if (width < 1 || height < 1 || width > PluginHost.MaxImageSide || height > PluginHost.MaxImageSide) { error = $"bad size {width}×{height}"; return null; }
            MemoryMappedFile map = null;
            MemoryMappedViewAccessor view = null;
            try
            {
                map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
                long size = HeaderBytes + (long)width * 4 * height;
                view = map.CreateViewAccessor(0, size, MemoryMappedFileAccess.Read);
                if (view.ReadInt32(0) != Magic || view.ReadInt32(8) != width || view.ReadInt32(12) != height || view.ReadInt32(16) != width * 4)
                {
                    error = "its header doesn't match";
                    view.Dispose(); map.Dispose();
                    return null;
                }
                return new SharedPictureView(map, view, width, height);
            }
            catch (Exception ex)
            {
                view?.Dispose(); map?.Dispose();
                error = ex.Message;
                return null;
            }
        }

        public void Changed(int x, int y, int w, int h)
        {
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(Width, x + Math.Max(0, w)), y1 = Math.Min(Height, y + Math.Max(0, h));
            if (x1 <= x0 || y1 <= y0) return;
            Version++;
            _recent[Version % _recent.Length] = (Version, x0, y0, x1 - x0, y1 - y0);
        }

        /// <summary>What changed after <paramref name="version"/>, as one rectangle (everything if that's too long ago).</summary>
        public (int x, int y, int w, int h) DirtySince(long version)
        {
            if (version <= 0 || Version - version >= _recent.Length) return (0, 0, Width, Height);
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = 0, y1 = 0;
            for (long v = version + 1; v <= Version; v++)
            {
                var r = _recent[v % _recent.Length];
                if (r.version != v) return (0, 0, Width, Height);
                x0 = Math.Min(x0, r.x); y0 = Math.Min(y0, r.y); x1 = Math.Max(x1, r.x + r.w); y1 = Math.Max(y1, r.y + r.h);
            }
            return x1 > x0 ? (x0, y0, x1 - x0, y1 - y0) : (0, 0, 0, 0);
        }

        /// <summary>A copy for the control surface's map (not torn: retried while the plugin writes).</summary>
        public IconPixels Snapshot()
        {
            if (Disposed) return null;
            var px = new byte[Bytes];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                long s = Sequence;
                if ((s & 1) != 0) continue;
                Marshal.Copy(Pixels, px, 0, px.Length);
                if (Sequence == s) return new IconPixels { Width = Width, Height = Height, Bgra = px };
            }
            return null;
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _map.Dispose();
        }
    }

    /// <summary>Phase 25 (#54): a plugin's two shared Direct3D textures, and which one holds the newest frame.</summary>
    internal sealed class SharedTextureInfo
    {
        public readonly IntPtr[] Handles;
        public readonly int Width, Height;
        public volatile int Front;
        /// <summary>The canvas couldn't open them (the plugin was told to share new ones).</summary>
        public volatile bool Lost;
        public bool Disposed;

        public SharedTextureInfo(IntPtr[] handles, int w, int h) { Handles = handles; Width = w; Height = h; }

        /// <summary>"handle0;handle1" → the two handles, or null if that isn't what it is.</summary>
        public static IntPtr[] ParseHandles(string text)
        {
            var parts = (text ?? "").Split(';');
            if (parts.Length != 2) return null;
            var handles = new IntPtr[2];
            for (int i = 0; i < 2; i++)
            {
                if (!long.TryParse(parts[i], out long h) || h == 0) return null;
                handles[i] = new IntPtr(h);
            }
            return handles;
        }
    }
}
