using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;

using Windows.Storage.Streams;

namespace DocumentViewer
{
    /// <summary>
    /// A PDF through Windows' own renderer (Windows.Data.Pdf: no download, no extra licence). Pages come out as pictures at
    /// the size asked for. One page renders at a time; everything here runs off the plugin's thread.
    /// </summary>
    internal sealed class PdfFile
    {
        private readonly PdfDocument _doc;
        private readonly SemaphoreSlim _one = new SemaphoreSlim(1, 1);
        private double _ratio = 1; // rendered pixels per pixel asked for (see RenderAsync)

        /// <summary>Each page's size in DIPs (1/96 inch).</summary>
        public readonly List<(double width, double height)> Pages = new List<(double, double)>();

        private PdfFile(PdfDocument doc)
        {
            _doc = doc;
            for (uint i = 0; i < doc.PageCount; i++)
                using (var page = doc.GetPage(i))
                    Pages.Add((Math.Max(1, page.Size.Width), Math.Max(1, page.Size.Height)));
        }

        /// <summary>
        /// Opens a PDF; throws with a readable message if it can't (protected, damaged). It's read into memory first: opened
        /// from the file, Windows' renderer keeps the file mapped, and it couldn't be saved over, moved or deleted while shown.
        /// </summary>
        public static async Task<PdfFile> OpenAsync(string path)
        {
            byte[] bytes;
            using (var f = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            {
                bytes = new byte[f.Length];
                int read = 0, n;
                while (read < bytes.Length && (n = f.Read(bytes, read, bytes.Length - read)) > 0) read += n;
            }
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            PdfDocument doc;
            try { doc = await PdfDocument.LoadFromStreamAsync(stream); }
            catch (Exception ex) when ((uint)ex.HResult == 0x8007052B) // ERROR_WRONG_PASSWORD
            { throw new InvalidOperationException("This PDF is protected with a password.", ex); }
            if (doc.IsPasswordProtected) throw new InvalidOperationException("This PDF is protected with a password.");
            return new PdfFile(doc);
        }

        /// <summary>Page <paramref name="index"/> as premultiplied BGRA, <paramref name="pixelWidth"/> wide, on white.</summary>
        public async Task<(byte[] bgra, int width, int height)> RenderAsync(int index, int pixelWidth)
        {
            await _one.WaitAsync().ConfigureAwait(false);
            try
            {
                using (var page = _doc.GetPage((uint)index))
                using (var stream = new InMemoryRandomAccessStream())
                {
                    var (w, h) = Pages[index];
                    uint pw = (uint)Math.Max(1, pixelWidth), ph = (uint)Math.Max(1, Math.Round(pixelWidth * h / w));
                    // The renderer scales the size it's given by its own idea of the DPI (on this PC 928 came out as 1670):
                    // ask for the size divided by that ratio, learnt from the last page, and scale to the exact size after.
                    double ratio = _ratio;
                    var options = new PdfPageRenderOptions
                    {
                        DestinationWidth = (uint)Math.Max(1, Math.Round(pw / ratio)), DestinationHeight = (uint)Math.Max(1, Math.Round(ph / ratio)),
                        BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                    };
                    await page.RenderToStreamAsync(stream, options);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    if (decoder.PixelWidth > 0) _ratio = Math.Max(0.25, Math.Min(4, decoder.PixelWidth / (double)options.DestinationWidth));
                    var transform = new BitmapTransform { ScaledWidth = pw, ScaledHeight = ph, InterpolationMode = BitmapInterpolationMode.Fant };
                    var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                                                               ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    return (data.DetachPixelData(), (int)pw, (int)ph);
                }
            }
            finally { _one.Release(); }
        }
    }
}
