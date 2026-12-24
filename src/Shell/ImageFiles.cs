using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InfiniDesktop.Shell
{
    /// <summary>Decodes image files (PNG, JPG, ICO, BMP, GIF, TIFF… anything WIC reads) into premultiplied BGRA pixels.</summary>
    internal static class ImageFiles
    {
        /// <summary>How far a photo is turned (degrees): phones save them as the sensor saw them and note which way is up.</summary>
        private static double Turn(BitmapSource frame)
        {
            try
            {
                switch ((frame.Metadata as BitmapMetadata)?.GetQuery("System.Photo.Orientation"))
                {
                    case ushort o when o == 3: return 180;
                    case ushort o when o == 6: return 90;
                    case ushort o when o == 8: return 270;
                }
            }
            catch (Exception) { } // a format without metadata
            return 0;
        }

        /// <summary>The image, scaled down (never up) to fit <paramref name="maxPixels"/> on its longer side.</summary>
        public static IconPixels Decode(string path, int maxPixels)
        {
            using (var stream = File.OpenRead(path))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                BitmapSource frame = decoder.Frames[0];
                // ICO files hold several sizes: take the largest.
                foreach (var f in decoder.Frames) if (f.PixelWidth > frame.PixelWidth) frame = f;
                double turn = Turn(frame);
                int originalW = frame.PixelWidth, originalH = frame.PixelHeight;
                double scale = Math.Min(1.0, (double)maxPixels / Math.Max(frame.PixelWidth, frame.PixelHeight));
                if (scale < 1) frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                if (turn != 0) { frame = new TransformedBitmap(frame, new RotateTransform(turn)); if (turn != 180) (originalW, originalH) = (originalH, originalW); }
                var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
                int w = converted.PixelWidth, h = converted.PixelHeight;
                var pixels = new byte[w * h * 4];
                converted.CopyPixels(pixels, w * 4, 0);
                return new IconPixels { Width = w, Height = h, Bgra = pixels, OriginalWidth = originalW, OriginalHeight = originalH };
            }
        }
    }
}
