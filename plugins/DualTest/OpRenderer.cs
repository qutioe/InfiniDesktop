using System;
using System.Collections.Generic;
using System.Numerics;
using InfiniDesktop.PluginSdk;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace DualTest
{
    /// <summary>
    /// Draws a display list with Direct2D the way InfiniDesktop does (same shapes, Segoe UI, alignment, "…" trimming), for
    /// the modes where the app draws the card itself: shared memory, GPU texture and its own window. Brushes belong to one
    /// render target, so make one renderer per target; text formats come from a shared DirectWrite factory.
    /// </summary>
    internal sealed class OpRenderer : IDisposable
    {
        private static readonly IDWriteFactory DWrite = Vortice.DirectWrite.DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        private static readonly Dictionary<(float, bool, int, int, bool), IDWriteTextFormat> Fonts = new Dictionary<(float, bool, int, int, bool), IDWriteTextFormat>();
        private static IDWriteInlineObject _ellipsis;

        private readonly ID2D1RenderTarget _rt;
        private readonly ID2D1SolidColorBrush _brush;

        public OpRenderer(ID2D1RenderTarget rt)
        {
            _rt = rt;
            _brush = rt.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
            rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale; // as InfiniDesktop's (premultiplied targets can't do ClearType)
        }

        /// <summary>Draws <paramref name="ops"/> (DIPs) at <paramref name="scale"/> pixels per DIP. The caller begins and ends the drawing.</summary>
        public void Draw(List<DrawOp> ops, float scale)
        {
            _rt.Transform = Matrix3x2.CreateScale(scale);
            foreach (var op in ops)
            {
                _brush.Color = new Color4(((op.Color >> 16) & 0xFF) / 255f, ((op.Color >> 8) & 0xFF) / 255f, (op.Color & 0xFF) / 255f, (op.Color >> 24) / 255f);
                var r = new Rect(op.X, op.Y, op.W, op.H);
                float thickness = op.Thickness > 0 ? op.Thickness : 1;
                switch (op.Kind)
                {
                    case DrawKind.FillRect: _rt.FillRectangle(r, _brush); break;
                    case DrawKind.StrokeRect: _rt.DrawRectangle(r, _brush, thickness); break;
                    case DrawKind.FillRoundRect: _rt.FillRoundedRectangle(new RoundedRectangle(r, op.Radius, op.Radius), _brush); break;
                    case DrawKind.StrokeRoundRect: _rt.DrawRoundedRectangle(new RoundedRectangle(r, op.Radius, op.Radius), _brush, thickness); break;
                    case DrawKind.Line: _rt.DrawLine(new Vector2(op.X, op.Y), new Vector2(op.X + op.W, op.Y + op.H), _brush, thickness); break;
                    case DrawKind.Text when !string.IsNullOrEmpty(op.Text) && op.W > 0 && op.H > 0:
                        _rt.DrawText(op.Text, Font(op.FontSize, op.Bold, op.Align, op.VAlign, op.Wrap), r, _brush, DrawTextOptions.Clip);
                        break;
                }
            }
            _rt.Transform = Matrix3x2.Identity;
        }

        private static IDWriteTextFormat Font(float size, bool bold, int align, int valign, bool wrap)
        {
            var key = (size, bold, align, valign, wrap);
            if (Fonts.TryGetValue(key, out var f)) return f;
            f = DWrite.CreateTextFormat("Segoe UI", bold ? FontWeight.SemiBold : FontWeight.Normal, FontStyle.Normal, size);
            f.WordWrapping = wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
            f.TextAlignment = align == 1 ? TextAlignment.Center : align == 2 ? TextAlignment.Trailing : TextAlignment.Leading;
            f.ParagraphAlignment = valign == 1 ? ParagraphAlignment.Center : valign == 2 ? ParagraphAlignment.Far : ParagraphAlignment.Near;
            if (!wrap)
            {
                _ellipsis = _ellipsis ?? DWrite.CreateEllipsisTrimmingSign(f);
                f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis);
            }
            Fonts[key] = f;
            return f;
        }

        public void Dispose() => _brush?.Dispose();
    }
}
