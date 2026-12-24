using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.ShellNative;

namespace InfiniDesktop.Shell
{
    /// <summary>Premultiplied BGRA pixels of one icon image, ready to become a Direct2D bitmap.</summary>
    internal sealed class IconPixels
    {
        public int Width, Height;
        public byte[] Bgra;
        /// <summary>The picture's own size before any scaling down (decoded images); 0 = same as Width/Height.</summary>
        public int OriginalWidth, OriginalHeight;
        /// <summary>Its colour as a dot, once worked out (<see cref="Rendering.IconColors.Amalgam"/>).</summary>
        public uint? DotColor;
    }

    internal sealed class IconResult
    {
        public CanvasItem Item;
        public int IconIndex;          // system image list index (−1 if the shell gave none)
        public int PixelSize;          // the size bucket this result is for
        public string DisplayName;     // shell display name (honors "hide extensions for known file types")
        public IconPixels Pixels;      // null when this index+size was already delivered earlier
    }

    /// <summary>
    /// Fetches real shell icons (design doc §4) off the UI thread. A dedicated STA thread calls SHGetFileInfo to get the
    /// item's system image list index and display name, then pulls the icon at the best available size from the system
    /// image lists and converts it to premultiplied BGRA.
    ///
    /// Many files share an index (all .txt files, say), so pixels are extracted once per (index, size) and later
    /// requests just report the index. Results are delivered through <see cref="Completed"/> on the loader thread;
    /// the owner marshals them to the UI thread.
    /// </summary>
    internal sealed class ShellIconLoader : IDisposable
    {
        private readonly BlockingCollection<(CanvasItem item, string path, int pixelSize)> _requests =
            new BlockingCollection<(CanvasItem, string, int)>();
        private readonly HashSet<(int index, int size)> _delivered = new HashSet<(int, int)>();
        private readonly Thread _thread;

        public event Action<IconResult> Completed;

        public ShellIconLoader()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Shell icon loader" };
            _thread.SetApartmentState(ApartmentState.STA); // shell APIs expect COM initialized as STA
            _thread.Start();
        }

        /// <summary>Queue an icon fetch. <paramref name="pixelSize"/> is the on-screen size in physical pixels.</summary>
        public void Request(CanvasItem item, int pixelSize)
        {
            if (!_requests.IsAddingCompleted) _requests.Add((item, item.Path, pixelSize));
        }

        /// <summary>Forget delivered pixels (e.g. after the consumer dropped its cache), so they get extracted again.</summary>
        public void ResetDelivered() => _requests.Add((null, null, -1));

        private void Run()
        {
            var lists = LoadImageLists();
            foreach (var (item, path, pixelSize) in _requests.GetConsumingEnumerable())
            {
                if (item == null) { _delivered.Clear(); continue; }
                try
                {
                    Completed?.Invoke(Load(item, path, pixelSize, lists));
                }
                catch (Exception ex)
                {
                    Log.Info($"Icon load failed for {path}: {ex.Message}");
                }
            }
        }

        private IconResult Load(CanvasItem item, string path, int pixelSize, List<(IImageList list, int size)> lists)
        {
            var info = new SHFILEINFO();
            // OVERLAYINDEX (needs SHGFI_ICON) puts the overlay (shortcut arrow, etc.) in the top 8 bits of iIcon.
            const uint what = SHGFI_SYSICONINDEX | SHGFI_DISPLAYNAME | SHGFI_ICON | SHGFI_OVERLAYINDEX;
            IntPtr hRet;
            if (Shell.DesktopShellIcons.IsShellKey(path) && SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _) == 0)
            {
                // Phase 19: a shell namespace item ("::{CLSID}"): its icon (the Recycle Bin's empty or full) and its name, by ID list.
                try { hRet = SHGetFileInfoPidl(pidl, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), what | SHGFI_PIDL); }
                finally { Marshal.FreeCoTaskMem(pidl); }
            }
            else hRet = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), what);
            if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon);
            int index = info.iIcon & 0x00FFFFFF, overlay = (info.iIcon >> 24) & 0xFF;
            var result = new IconResult
            {
                Item = item,
                IconIndex = hRet == IntPtr.Zero ? -1 : info.iIcon, // index+overlay together are the cache key
                PixelSize = pixelSize,
                DisplayName = string.IsNullOrEmpty(info.szDisplayName) ? null : info.szDisplayName,
            };
            if (result.IconIndex < 0 || lists.Count == 0) { result.IconIndex = -1; return result; }
            if (!_delivered.Add((result.IconIndex, pixelSize))) return result; // pixels already sent

            // Smallest system list that is at least as big as needed (downscaling looks better than upscaling).
            var pick = lists[lists.Count - 1];
            foreach (var l in lists) if (l.size >= pixelSize) { pick = l; break; }

            // A program without a big picture of its own: the biggest list holds its small one, in the corner of an empty
            // square. The next list down has it at its full size.
            if (pick.size >= 128 && lists.Count > 1 && pick.list.GetIcon(index, ILD_TRANSPARENT, out IntPtr plain) == 0 && plain != IntPtr.Zero)
            {
                try { if (OnlyInCorner(ToPixels(plain), lists[lists.Count - 2].size)) pick = lists[lists.Count - 2]; }
                finally { DestroyIcon(plain); }
            }

            if (pick.list.GetIcon(index, ILD_TRANSPARENT | (overlay << 8) /* INDEXTOOVERLAYMASK */, out IntPtr hIcon) != 0 || hIcon == IntPtr.Zero) return result;
            try { result.Pixels = ToPixels(hIcon); }
            finally { DestroyIcon(hIcon); }
            return result;
        }

        /// <summary>The picture has nothing outside its top-left <paramref name="corner"/> pixels.</summary>
        internal static bool OnlyInCorner(IconPixels p, int corner)
        {
            if (p.Width <= corner && p.Height <= corner) return false;
            for (int y = 0; y < p.Height; y++)
                for (int x = y < corner ? corner : 0; x < p.Width; x++)
                    if (p.Bgra[(y * p.Width + x) * 4 + 3] != 0) return false;
            return true;
        }

        private static List<(IImageList, int)> LoadImageLists()
        {
            var lists = new List<(IImageList, int)>();
            foreach (int which in new[] { SHIL_SMALL, SHIL_LARGE, SHIL_EXTRALARGE, SHIL_JUMBO })
            {
                Guid iid = IID_IImageList;
                if (SHGetImageList(which, ref iid, out IImageList list) != 0 || list == null) continue;
                list.GetIconSize(out int cx, out _);
                lists.Add((list, cx));
            }
            lists.Sort((a, b) => a.Item2.CompareTo(b.Item2));
            Log.Info("System image lists: " + string.Join(", ", lists.ConvertAll(l => l.Item2 + "px")));
            return lists;
        }

        /// <summary>HICON → premultiplied BGRA. GDI+ handles 32-bit alpha icons and old mask-only icons alike.</summary>
        private static IconPixels ToPixels(IntPtr hIcon)
        {
            using (var icon = Icon.FromHandle(hIcon))
            using (var bmp = icon.ToBitmap())
            {
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    var pixels = new byte[bmp.Width * bmp.Height * 4];
                    for (int y = 0; y < bmp.Height; y++)
                        Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * bmp.Width * 4, bmp.Width * 4);
                    return new IconPixels { Width = bmp.Width, Height = bmp.Height, Bgra = pixels };
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }
        }

        public void Dispose()
        {
            _requests.CompleteAdding();
            _thread.Join(1000);
        }
    }
}
