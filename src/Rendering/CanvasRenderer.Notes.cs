using System;
using System.Collections.Generic;
using System.Numerics;
using InfiniDesktop.Canvas;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>#70 (Phase 35): notes (text on a card) and labels (text alone) on the canvas.</summary>
    internal sealed partial class CanvasRenderer
    {
        private void DrawNoteItem(ID2D1RenderTarget rt, CanvasItem item)
        {
            if (!(item.Payload is NoteRecord note)) return;
            var b = item.Bounds;
            var rect = new Rect((float)b.X, (float)b.Y, (float)b.Width, (float)b.Height);
            float alpha = item.PendingDelete ? 0.3f : 1f;
            if (item.IsSelected)
            {
                var sel = new Rect(rect.X - 3, rect.Y - 3, rect.Width + 6, rect.Height + 6);
                _brush.Color = SelectionFill;
                rt.FillRoundedRectangle(new RoundedRectangle(sel, 6, 6), _brush);
                _brush.Color = SelectionEdge;
                rt.DrawRoundedRectangle(new RoundedRectangle(sel, 6, 6), _brush, 1f);
            }

            var look = NoteLook.Colors[note.Color];
            var format = NoteText.Format(NoteLook.Sizes[note.Size].font, heading: note.Size == NoteLook.Sizes.Length - 1);
            if (note.Card)
            {
                // A soft shadow, the card, then the text inside its padding.
                _brush.Color = new Color4(0f, 0f, 0f, 0.25f * alpha);
                rt.FillRoundedRectangle(new RoundedRectangle(new Rect(rect.X + 2, rect.Y + 3, rect.Width, rect.Height), 6, 6), _brush);
                _brush.Color = WithAlpha(ToColor(look.card), alpha);
                rt.FillRoundedRectangle(new RoundedRectangle(rect, 6, 6), _brush);
                float pad = (float)NoteLook.CardPadding;
                var textRect = new Rect(rect.X + pad, rect.Y + pad, Math.Max(1, rect.Width - 2 * pad), Math.Max(1, rect.Height - 2 * pad));
                _brush.Color = WithAlpha(ToColor(look.text), alpha);
                using (var layout = _dwrite.CreateTextLayout(note.Text ?? "", format, (float)NoteLook.CardWrapWidth, textRect.Height + 1000))
                    rt.DrawTextLayout(new Vector2(textRect.X, textRect.Y), layout, _brush, DrawTextOptions.None);
            }
            else
            {
                // A label: the text alone, with the same glow as icon labels so it reads on any background.
                var layout = LabelLayout(note.Text ?? "", format, new Rect(rect.X + 2, rect.Y + 2, Math.Max(1, rect.Width), Math.Max(1, rect.Height)));
                var origin = new Vector2(rect.X + 2, rect.Y + 2);
                float glow = (float)Math.Max(0.4, Math.Min(1, LabelGlow));
                _brush.Color = new Color4(0f, 0f, 0f, PerPass((0.35f + 0.6f * glow) * alpha, Ring1.Length));
                float spread = Math.Max(1f, (float)NoteLook.Sizes[note.Size].font / 16f); // bigger text, wider glow
                foreach (var o in Ring1) rt.DrawTextLayout(origin + o * spread, layout, _brush, DrawTextOptions.None);
                _brush.Color = WithAlpha(ToColor(NoteLook.LabelColors[note.Color]), alpha);
                rt.DrawTextLayout(origin, layout, _brush, DrawTextOptions.None);
            }
        }

        private static Color4 WithAlpha(Color4 c, float alpha) => new Color4(c.R, c.G, c.B, c.A * alpha);
    }

    /// <summary>#70: text formats for notes, and measuring their text (shared by every monitor's renderer).</summary>
    internal static class NoteText
    {
        private static IDWriteFactory _factory;
        private static readonly Dictionary<(double, bool), IDWriteTextFormat> Formats = new Dictionary<(double, bool), IDWriteTextFormat>();

        private static IDWriteFactory Factory => _factory ??= DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);

        public static IDWriteTextFormat Format(double size, bool heading)
        {
            if (Formats.TryGetValue((size, heading), out var f)) return f;
            f = Factory.CreateTextFormat("Segoe UI", heading ? FontWeight.SemiBold : FontWeight.Normal, FontStyle.Normal, (float)size);
            f.WordWrapping = WordWrapping.Wrap;
            Formats[(size, heading)] = f;
            return f;
        }

        /// <summary>For <see cref="NoteLook.Measure"/>: the text's real size, wrapped at <paramref name="wrap"/> (0 = never).</summary>
        public static (double w, double h) Measure(string text, double size, double wrap)
        {
            try
            {
                var format = Format(size, heading: size >= NoteLook.Sizes[NoteLook.Sizes.Length - 1].font);
                using (var layout = Factory.CreateTextLayout(text ?? "", format, wrap > 0 ? (float)wrap : 100000f, 100000f))
                {
                    var m = layout.Metrics;
                    return (Math.Ceiling(m.WidthIncludingTrailingWhitespace) + 1, Math.Ceiling(m.Height) + 1);
                }
            }
            catch (Exception ex)
            {
                Log.Info("Measuring a note failed: " + ex.Message);
                return NoteLook.Estimate(text, size, wrap);
            }
        }
    }
}
