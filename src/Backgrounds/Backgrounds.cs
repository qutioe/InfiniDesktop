using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using InfiniDesktop.Shell;

namespace InfiniDesktop.Backgrounds
{
    /// <summary>
    /// A desktop's background, or the global default (design doc §10; Phase 8 decisions in
    /// docs/phase8-backgrounds-decisions.md). Saved in a folder's layout file, a virtual desktop's file, or settings.json.
    /// </summary>
    [DataContract]
    internal sealed class BackgroundRecord
    {
        public const string Colour = "Colour", Image = "Image", Windows = "Windows", Default = "Default";

        /// <summary>
        /// Colour, Image, Windows (your Windows wallpaper; the global default only, B7), or Default (a desktop that follows
        /// the default's picture or colour and only sets its own grid visibility, B5b).
        /// </summary>
        [DataMember(Order = 0)] public string Kind = Colour;
        /// <summary>"#RRGGBB": the whole background for Colour; behind a see-through or single image for Image.</summary>
        [DataMember(Order = 1)] public string ColourHex = DefaultColour;
        /// <summary>The image's file name in the background store (B4: a copy, not the original).</summary>
        [DataMember(Order = 2, EmitDefaultValue = false)] public string ImageFile;
        /// <summary>B1: 0 = fixed to the screen … 1 = moves with the canvas.</summary>
        [DataMember(Order = 3)] public double Parallax;
        /// <summary>B3, screen-fixed: Fill, Fit, Stretch or Center.</summary>
        [DataMember(Order = 4)] public string Sizing = "Fill";
        /// <summary>B2, canvas-placed: Tile or Single.</summary>
        [DataMember(Order = 5)] public string Overflow = "Tile";
        /// <summary>Canvas-placed: the image's size relative to "fills the screen" (1 = one screen per tile).</summary>
        [DataMember(Order = 6)] public double Scale = 1;
        /// <summary>B5: the image's visibility, 0 = not seen … 1 = fully shown (the colour shows through).</summary>
        [DataMember(Order = 7)] public double ImageOpacity = 1;
        /// <summary>B5b: this desktop's grid visibility (0 = off … 1 = as before), or null to use the global one.</summary>
        [DataMember(Order = 8, EmitDefaultValue = false)] public double? GridOpacity;
        /// <summary>Canvas-placed: the canvas point the image is centred on (where you were looking when you set it).</summary>
        [DataMember(Order = 9)] public double AnchorX = Canvas.CanvasShape.LegacySide / 2, AnchorY = Canvas.CanvasShape.LegacySide / 2;

        public const string DefaultColour = "#131519"; // the canvas colour the app always had

        public BackgroundRecord Copy() => (BackgroundRecord)MemberwiseClone();

        public BackgroundRecord Sanitized()
        {
            if (Kind != Image && Kind != Windows && Kind != Default) Kind = Colour;
            if (ParseColour(ColourHex) == null) ColourHex = DefaultColour;
            Parallax = Clamp(Parallax, 0, 1, 0);
            Scale = Clamp(Scale, 0.1, 10, 1);
            ImageOpacity = Clamp(ImageOpacity, 0, 1, 1);
            if (GridOpacity is double g) GridOpacity = Clamp(g, 0, 1, 1);
            if (Sizing != "Fit" && Sizing != "Stretch" && Sizing != "Center") Sizing = "Fill";
            if (Overflow != "Single") Overflow = "Tile";
            if (double.IsNaN(AnchorX) || double.IsInfinity(AnchorX)) AnchorX = Canvas.CanvasShape.LegacySide / 2;
            if (double.IsNaN(AnchorY) || double.IsInfinity(AnchorY)) AnchorY = Canvas.CanvasShape.LegacySide / 2;
            return this;
        }

        private static double Clamp(double v, double lo, double hi, double fallback) => double.IsNaN(v) ? fallback : Math.Max(lo, Math.Min(hi, v));

        /// <summary>"#RRGGBB" (or "RRGGBB") → 0xFFRRGGBB, or null if it isn't one.</summary>
        public static uint? ParseColour(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            hex = hex.Trim().TrimStart('#');
            return hex.Length == 6 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint rgb) ? 0xFF000000 | rgb : (uint?)null;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext _)
        {
            Kind = Colour; ColourHex = DefaultColour; Sizing = "Fill"; Overflow = "Tile"; Scale = 1; ImageOpacity = 1;
            AnchorX = Canvas.CanvasShape.LegacySide / 2; AnchorY = Canvas.CanvasShape.LegacySide / 2;
        }
    }

    /// <summary>
    /// The copies of background images (B4), in <c>%LOCALAPPDATA%\InfiniDesktop\backgrounds\</c>, named by a hash of their
    /// content so the same picture chosen twice is stored once.
    /// </summary>
    internal static class BackgroundImages
    {
        public static string Directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "backgrounds");

        /// <summary>Copies an image into the store; returns its stored file name. Throws if it can't be read or copied.</summary>
        public static string Import(string source)
        {
            ImageFiles.Decode(source, 64); // it must be a picture WIC can read (throws otherwise)
            string hash;
            using (var sha = SHA1.Create())
            using (var s = File.OpenRead(source))
                hash = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").Substring(0, 16).ToLowerInvariant();
            string name = hash + Path.GetExtension(source).ToLowerInvariant();
            System.IO.Directory.CreateDirectory(Directory);
            string dest = Path.Combine(Directory, name);
            if (!File.Exists(dest)) File.Copy(source, dest);
            return name;
        }

        public static string PathOf(string name) => string.IsNullOrEmpty(name) ? null : Path.Combine(Directory, Path.GetFileName(name));
    }

    /// <summary>What Windows' own desktop shows (B7): a picture, or a solid colour.</summary>
    internal static class WindowsWallpaper
    {
        /// <summary>The picture's file, or null when Windows shows a solid colour (or nothing can be found).</summary>
        public static string Path()
        {
            if (IsSolidColour()) return null;
            var sb = new System.Text.StringBuilder(1024);
            if (SystemParametersInfo(0x0073 /* SPI_GETDESKWALLPAPER */, (uint)sb.Capacity, sb, 0) && sb.Length > 0 && File.Exists(sb.ToString())) return sb.ToString();
            // Spotlight, slideshows and some themes leave that empty; Windows keeps the picture it shows here.
            string cached = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            return File.Exists(cached) ? cached : null;
        }

        /// <summary>Windows' desktop colour (Control Panel\Colors\Background, "r g b"), used when it shows a solid colour.</summary>
        public static uint? Colour()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors"))
                {
                    var parts = (k?.GetValue("Background") as string)?.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts == null || parts.Length != 3) return null;
                    return 0xFF000000 | (uint.Parse(parts[0]) << 16) | (uint.Parse(parts[1]) << 8) | uint.Parse(parts[2]);
                }
            }
            catch { return null; }
        }

        private static bool IsSolidColour()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers"))
                    return k?.GetValue("BackgroundType") is int t && t == 1;
            }
            catch { return false; }
        }

        [DllImport("user32", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfo(uint action, uint param, System.Text.StringBuilder value, uint winIni);
    }

    /// <summary>A background ready to draw: the colour, the decoded image (null while loading or without one), the settings.</summary>
    internal sealed class ResolvedBackground
    {
        public uint ColourArgb = 0xFF131519;
        public string ImageKey;              // the file the pixels came from (bitmap cache key)
        public IconPixels Pixels;            // null: no image (or not decoded yet)
        public BackgroundRecord Settings = new BackgroundRecord();
        public double GridOpacity = 1;

        public bool HasImage => Pixels != null && Settings.ImageOpacity > 0;
    }

    /// <summary>Where a background image goes on screen (B1–B3, B8b). Pure geometry, in DIPs.</summary>
    internal static class BackgroundLayout
    {
        /// <summary>A screen-fixed image (parallax 0) on a screen of <paramref name="vw"/>×<paramref name="vh"/>.</summary>
        public static (double x, double y, double w, double h) ScreenFixed(double imgW, double imgH, double vw, double vh, string sizing)
        {
            imgW = Math.Max(1, imgW); imgH = Math.Max(1, imgH);
            switch (sizing)
            {
                case "Stretch": return (0, 0, vw, vh);
                case "Center": return ((vw - imgW) / 2, (vh - imgH) / 2, imgW, imgH);
                case "Fit":
                {
                    double s = Math.Min(vw / imgW, vh / imgH);
                    return ((vw - imgW * s) / 2, (vh - imgH * s) / 2, imgW * s, imgH * s);
                }
                default: // Fill
                {
                    double s = Math.Max(vw / imgW, vh / imgH);
                    return ((vw - imgW * s) / 2, (vh - imgH * s) / 2, imgW * s, imgH * s);
                }
            }
        }

        /// <summary>A canvas-placed image's size: as big as "fills the screen", times the scale.</summary>
        public static (double w, double h) TileSize(double imgW, double imgH, double vw, double vh, double scale)
        {
            imgW = Math.Max(1, imgW); imgH = Math.Max(1, imgH);
            double s = Math.Max(vw / imgW, vh / imgH) * scale;
            return (imgW * s, imgH * s);
        }

        /// <summary>
        /// Where a canvas-placed image's centre is on screen, for parallax <paramref name="p"/> (0…1]. Chosen so that with
        /// the view centred on the anchor the image is centred on screen whatever p is; panning moves it at p × the speed.
        /// </summary>
        public static (double x, double y) Centre(double anchorX, double anchorY, double camX, double camY, double p, double vw, double vh) =>
            ((anchorX - vw / 2) * p + vw / 2 - camX * p, (anchorY - vh / 2) * p + vh / 2 - camY * p);
    }
}
