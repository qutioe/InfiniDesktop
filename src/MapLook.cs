using System;
using System.Globalization;
using System.Runtime.Serialization;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 28 (docs/settings-file.md): how the boxes on the maps look: other computers' views (#49), other monitors' views
    /// (#14) and bookmarks. Not in the Settings panel; edit settings.json ("MapLook") while InfiniDesktop isn't running.
    /// Every value is written out, so the file shows what can be changed; a missing or bad value takes its default.
    /// </summary>
    [DataContract]
    internal sealed class MapLook
    {
        [DataMember(Order = 0)] public BoxLook OtherComputers;
        [DataMember(Order = 1)] public BoxLook OtherMonitors;
        [DataMember(Order = 2)] public BoxLook Bookmarks;

        public static BoxLook DefaultOtherComputers => new BoxLook { Color = "#5CD178", Outline = BoxLook.Solid, OutlineOpacity = 0.45, FillOpacity = 0.03, LabelOpacity = 0.5 };
        public static BoxLook DefaultOtherMonitors => new BoxLook { Color = "#9CC2FF", Outline = BoxLook.Dashed, OutlineOpacity = 0.55, FillOpacity = 0.05, LabelOpacity = 0.5 };
        public static BoxLook DefaultBookmarks => new BoxLook { Color = "#F0C060", Outline = BoxLook.Dotted, OutlineOpacity = 0.55, FillOpacity = 0.08, LabelOpacity = 0.55 };

        public MapLook() { Sanitize(); }

        /// <summary>Fills in what's missing and puts every value in range.</summary>
        public MapLook Sanitize()
        {
            OtherComputers = BoxLook.Complete(OtherComputers, DefaultOtherComputers);
            OtherMonitors = BoxLook.Complete(OtherMonitors, DefaultOtherMonitors);
            Bookmarks = BoxLook.Complete(Bookmarks, DefaultBookmarks);
            return this;
        }
    }

    [DataContract]
    internal sealed class BoxLook
    {
        public const string Solid = "Solid", Dashed = "Dashed", Dotted = "Dotted", None = "None";

        /// <summary>"#RRGGBB" (or "#AARRGGBB": the alpha multiplies the opacities below).</summary>
        [DataMember(Order = 0)] public string Color;
        /// <summary>Solid, Dashed, Dotted or None.</summary>
        [DataMember(Order = 1)] public string Outline;
        /// <summary>0 (invisible) to 1 (full colour).</summary>
        [DataMember(Order = 2)] public double? OutlineOpacity;
        [DataMember(Order = 3)] public double? FillOpacity;
        /// <summary>The name in the box (0 hides it). Names are cut to the box's width.</summary>
        [DataMember(Order = 4)] public double? LabelOpacity;

        public static BoxLook Complete(BoxLook b, BoxLook d)
        {
            if (b == null) return d;
            if (Parse(b.Color) == null) b.Color = d.Color;
            b.Outline = b.Outline == null ? d.Outline
                : string.Equals(b.Outline, Solid, StringComparison.OrdinalIgnoreCase) ? Solid
                : string.Equals(b.Outline, Dashed, StringComparison.OrdinalIgnoreCase) ? Dashed
                : string.Equals(b.Outline, Dotted, StringComparison.OrdinalIgnoreCase) ? Dotted
                : string.Equals(b.Outline, None, StringComparison.OrdinalIgnoreCase) ? None : d.Outline;
            b.OutlineOpacity = Clamp(b.OutlineOpacity, d.OutlineOpacity.Value);
            b.FillOpacity = Clamp(b.FillOpacity, d.FillOpacity.Value);
            b.LabelOpacity = Clamp(b.LabelOpacity, d.LabelOpacity.Value);
            return b;
        }

        private static double Clamp(double? v, double fallback) => v is double x && !double.IsNaN(x) ? Math.Max(0, Math.Min(1, x)) : fallback;

        /// <summary>The colour as ARGB, or null if it isn't one.</summary>
        public static uint? Parse(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().TrimStart('#');
            if ((s.Length != 6 && s.Length != 8) || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)) return null;
            return s.Length == 6 ? 0xFF000000 | v : v;
        }

        private uint Argb => Parse(Color) ?? 0xFFFFFFFF;

        /// <summary>The colour at an opacity (0–1), as ARGB.</summary>
        private uint At(double? opacity)
        {
            uint c = Argb;
            double a = ((c >> 24) / 255.0) * (opacity ?? 1);
            return ((uint)Math.Round(Math.Max(0, Math.Min(1, a)) * 255) << 24) | (c & 0xFFFFFF);
        }

        public uint OutlineArgb => At(Outline == None ? 0 : OutlineOpacity);
        public uint FillArgb => At(FillOpacity);
        public uint LabelArgb => At(LabelOpacity);
        public bool HasOutline => Outline != None && OutlineOpacity > 0;
        public bool HasLabel => LabelOpacity > 0;

        /// <summary>The dash pattern in line widths (null: solid).</summary>
        public double[] Dashes => Outline == Dashed ? new double[] { 4, 3 } : Outline == Dotted ? new double[] { 1.5, 2 } : null;
    }
}
