using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>#75 (Phase 35): notices, stacked at the bottom left of the screen (see <see cref="InfiniDesktop.Notices"/>).</summary>
    internal sealed partial class CanvasRenderer
    {
        /// <summary>The notices to show now (oldest first), or null. Set by the owner each frame.</summary>
        public IReadOnlyList<string> NoticeTexts { get; set; }

        private IDWriteTextFormat _noticeText;
        private const float NoticeWidth = 460, NoticePad = 10, NoticeGap = 8, NoticeMargin = 18;

        private void DrawNotices(ID2D1RenderTarget rt, double viewHeight)
        {
            var texts = NoticeTexts;
            if (texts == null || texts.Count == 0) return;
            if (_noticeText == null)
            {
                _noticeText = _dwrite.CreateTextFormat("Segoe UI", 13f);
                _noticeText.WordWrapping = WordWrapping.Wrap;
            }
            float bottom = (float)viewHeight - NoticeMargin;
            for (int i = texts.Count - 1; i >= 0; i--) // newest at the bottom
            {
                using (var layout = _dwrite.CreateTextLayout(texts[i], _noticeText, NoticeWidth - 2 * NoticePad, 1000f))
                {
                    var m = layout.Metrics;
                    float h = m.Height + 2 * NoticePad, w = Math.Min(NoticeWidth, m.WidthIncludingTrailingWhitespace + 2 * NoticePad + 4);
                    var box = new Rect(NoticeMargin, bottom - h, w, h);
                    _brush.Color = new Color4(0.09f, 0.10f, 0.13f, 0.92f);
                    rt.FillRoundedRectangle(new RoundedRectangle(box, 8, 8), _brush);
                    _brush.Color = new Color4(0.98f, 0.75f, 0.35f, 0.9f); // an amber edge: worth a look, not an alarm
                    rt.FillRectangle(new Rect(box.X, box.Y + 6, 3, box.Height - 12), _brush);
                    _brush.Color = new Color4(0.92f, 0.93f, 0.95f, 1f);
                    rt.DrawTextLayout(new Vector2(box.X + NoticePad + 2, box.Y + NoticePad), layout, _brush, DrawTextOptions.None);
                    bottom -= h + NoticeGap;
                }
            }
        }
    }
}
