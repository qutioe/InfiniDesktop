using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using InfiniDesktop.PluginSdk;

namespace DocumentViewer
{
    /// <summary>A PDF page: fit to the width (times the zoom), centred when narrower, on a gap below the previous one.</summary>
    internal sealed class PageBlock : Block
    {
        public int Index;
        public double PageWidth, PageHeight;
        public PdfPictures Pictures;
        private const double Gap = 10;

        private double DrawWidth(Ctx c) => c.Width * c.Zoom;

        public override double Measure(Ctx c) => (Index == 0 ? 0 : Gap) + DrawWidth(c) * PageHeight / PageWidth;

        public override void Draw(Ctx c, List<DrawOp> ops, double x, double y, double height)
        {
            double w = DrawWidth(c), h = w * PageHeight / PageWidth, top = y + (Index == 0 ? 0 : Gap);
            double left = w < c.Width ? x + (c.Width - w) / 2 : x;
            int id = Pictures.Picture(Index, (int)Math.Round(w * c.Inst.Scale));
            if (id != 0) ops.Add(DrawOp.Picture(id, (float)left, (float)top, (float)w, (float)h));
            else
            {
                // Not rendered yet: the paper, and its number.
                ops.Add(DrawOp.Rect((float)left, (float)top, (float)w, (float)h, 0xFFF4F4F2));
                ops.Add(DrawOp.Label("Page " + (Index + 1), (float)left, (float)top, (float)w, (float)Math.Min(h, 60), 12, 0xFF9098A4, align: 1));
            }
        }
    }

    /// <summary>
    /// An instance's rendered PDF pages: the pages being shown get pictures at the size they're drawn (re-rendered when
    /// that changes a lot), one page at a time in the background; pages scrolled well away give theirs back.
    /// </summary>
    internal sealed class PdfPictures : IDisposable
    {
        private readonly PluginBase _plugin;
        private readonly PluginInstance _inst;
        private readonly PdfFile _pdf;
        private readonly Action _redraw;
        // Phase 25 (#54): pages are shared pictures (read straight from memory; through the pipe on another computer).
        private readonly Dictionary<int, (SharedPicture picture, int px)> _shown = new Dictionary<int, (SharedPicture, int)>();
        private readonly Dictionary<int, int> _wanted = new Dictionary<int, int>(); // page → pixel width
        private bool _busy, _disposed;

        /// <summary>Largest picture: 2,600 pixels wide, 40 MB.</summary>
        public const int MaxPixelWidth = 2600;
        public const long MaxBytes = 40L * 1024 * 1024;

        public PdfPictures(PluginBase plugin, PluginInstance inst, PdfFile pdf, Action redraw)
        {
            _plugin = plugin; _inst = inst; _pdf = pdf; _redraw = redraw;
        }

        /// <summary>The page's picture id (0 if none yet); asks for one at <paramref name="pixelWidth"/> if it's missing or
        /// far off (a picture within ×0.8–1.25 of the wanted size is kept, so small resizes don't re-render).</summary>
        public int Picture(int page, int pixelWidth)
        {
            int want = PixelWidthFor(page, pixelWidth);
            if (_shown.TryGetValue(page, out var s) && s.px >= want * 0.8 && s.px <= want * 1.25) return s.picture.Id;
            _wanted[page] = want;
            Pump();
            return _shown.TryGetValue(page, out s) ? s.picture.Id : 0; // the old one meanwhile
        }

        internal int PixelWidthFor(int page, int pixelWidth)
        {
            var (w, h) = _pdf.Pages[page];
            int px = Math.Max(16, Math.Min(MaxPixelWidth, (pixelWidth + 31) / 32 * 32)); // steps of 32: fewer re-renders
            double tall = h / w;
            while (px > 16 && ((long)px * (long)Math.Ceiling(px * tall) * 4 > MaxBytes || px * tall > PluginBase.MaxImageSide)) px -= 32;
            return px;
        }

        /// <summary>Pages [first, last] are on screen: those more than one page away give their pictures back.</summary>
        public void Keep(int first, int last)
        {
            foreach (var page in _shown.Keys.Where(p => p < first - 1 || p > last + 1).ToList())
            {
                _shown[page].picture.Dispose();
                _shown.Remove(page);
            }
            foreach (var page in _wanted.Keys.Where(p => p < first - 1 || p > last + 1).ToList()) _wanted.Remove(page);
        }

        private void Pump()
        {
            if (_busy || _disposed || _wanted.Count == 0) return;
            var (page, px) = _wanted.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)).First();
            _wanted.Remove(page);
            _busy = true;
            Task.Run(() => _pdf.RenderAsync(page, px)).ContinueWith(t => _plugin.Post(() =>
            {
                _busy = false;
                if (_disposed) return;
                if (t.IsFaulted) _plugin.Log($"Page {page + 1} didn't render: {t.Exception?.InnerException?.Message}");
                else
                {
                    var (bgra, w, h) = t.Result;
                    try
                    {
                        // Recorded at the size asked for, which is what later requests compare with.
                        // A picture of the same size is rewritten in place; another size gets a new one.
                        if (!_shown.TryGetValue(page, out var old) || old.picture.Width != w || old.picture.Height != h)
                        {
                            old.picture?.Dispose();
                            old = (_plugin.CreateSharedPicture(w, h), px);
                        }
                        old.picture.Write(bgra);
                        _shown[page] = (old.picture, px);
                    }
                    catch (Exception ex) { _plugin.Log($"Page {page + 1} couldn't be shown: {ex.Message}"); }
                    _redraw();
                }
                Pump();
            }));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var s in _shown.Values) s.picture.Dispose();
            _shown.Clear();
            _wanted.Clear();
        }
    }
}
