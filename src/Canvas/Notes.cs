using System;
using System.Runtime.Serialization;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// #70 (Phase 35, docs/phase35-decisions.md): text placed anywhere on a desktop to signpost it. Two looks: a plain
    /// <b>label</b> (text only, like a heading painted on the canvas) and a <b>note</b> (text on a card). Saved in the
    /// desktop's layout, so it moves with the desktop between computers. Its size is in canvas units, so it zooms with
    /// the canvas like everything else.
    /// </summary>
    [DataContract]
    internal sealed class NoteRecord
    {
        [DataMember(Order = 0)] public string Id;
        [DataMember(Order = 1)] public double X;
        [DataMember(Order = 2)] public double Y;
        [DataMember(Order = 3)] public string Text;
        /// <summary>Index into <see cref="NoteLook.Sizes"/>.</summary>
        [DataMember(Order = 4)] public int Size;
        /// <summary>A card behind the text (a note) rather than the text alone (a label).</summary>
        [DataMember(Order = 5)] public bool Card;
        /// <summary>Index into <see cref="NoteLook.Colors"/>.</summary>
        [DataMember(Order = 6, EmitDefaultValue = false)] public int Color;

        public static NoteRecord New(double x, double y, string text, bool card) => new NoteRecord
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 12),
            X = x, Y = y, Text = text, Card = card,
            Size = card ? 1 : 2,
        };

        /// <summary>A record as read from a file (hand-edited, or from a newer version): within range.</summary>
        public NoteRecord Sanitized()
        {
            if (string.IsNullOrEmpty(Id)) Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            if (double.IsNaN(X) || double.IsInfinity(X)) X = 0;
            if (double.IsNaN(Y) || double.IsInfinity(Y)) Y = 0;
            Text = Text ?? "";
            Size = Math.Max(0, Math.Min(NoteLook.Sizes.Length - 1, Size));
            Color = Math.Max(0, Math.Min(NoteLook.Colors.Length - 1, Color));
            return this;
        }
    }

    /// <summary>#70: how notes and labels look (canvas units).</summary>
    internal static class NoteLook
    {
        public static readonly (double font, string name)[] Sizes = { (12, "Small"), (16, "Medium"), (28, "Large"), (56, "Heading") };

        /// <summary>Card colours (ARGB) and the text colour on them; a label uses the text colour of the first only as its tint.</summary>
        public static readonly (uint card, uint text, string name)[] Colors =
        {
            (0xF0F4E3A1, 0xFF2B2A24, "Yellow"),
            (0xF0BFE3C6, 0xFF1F2B22, "Green"),
            (0xF0BCD4F5, 0xFF1D2633, "Blue"),
            (0xF0F2C4CF, 0xFF33222A, "Pink"),
            (0xE6262B35, 0xFFE6E9EF, "Dark"),
        };

        /// <summary>Label text colours, by the same index (a label has no card).</summary>
        public static readonly uint[] LabelColors = { 0xFFF6F0D8, 0xFFD5F2DC, 0xFFD8E6FB, 0xFFF7DCE3, 0xFFE6E9EF };

        /// <summary>The widest a note's text runs before it wraps (a label never wraps).</summary>
        public const double CardWrapWidth = 260;
        public const double CardPadding = 10;

        /// <summary>
        /// The text's size (width, height) at a font size, wrapped at <paramref name="wrap"/> (0 = no wrapping). Set by the
        /// renderer (DirectWrite); until then, and in tests, an estimate.
        /// </summary>
        public static Func<string, double, double, (double w, double h)> Measure = Estimate;

        public static (double w, double h) Estimate(string text, double font, double wrap)
        {
            var lines = (text ?? "").Replace("\r", "").Split('\n');
            double width = 0, height = 0;
            foreach (string line in lines)
            {
                double w = Math.Max(1, line.Length) * font * 0.55;
                int rows = wrap > 0 ? Math.Max(1, (int)Math.Ceiling(w / wrap)) : 1;
                width = Math.Max(width, wrap > 0 ? Math.Min(w, wrap) : w);
                height += rows * font * 1.33;
            }
            return (Math.Ceiling(width), Math.Ceiling(height));
        }

        /// <summary>The note's footprint on the canvas.</summary>
        public static (double w, double h) SizeOf(NoteRecord note)
        {
            double font = Sizes[note.Size].font;
            var (w, h) = Measure(string.IsNullOrEmpty(note.Text) ? " " : note.Text, font, note.Card ? CardWrapWidth : 0);
            double pad = note.Card ? CardPadding * 2 : 4;
            return (Math.Max(24, w + pad), Math.Max(font, h + pad));
        }
    }
}
