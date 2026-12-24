using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.PluginSdk;

namespace DocumentViewer
{
    /// <summary>What a block is laid out and drawn with: the text width available, the zoom, and the host's text layout.</summary>
    internal sealed class Ctx
    {
        public PluginBase Plugin;
        public PluginInstance Inst;
        /// <summary>The content width (DIPs), between the side margins.</summary>
        public double Width;
        public double Zoom = 1;
    }

    /// <summary>A link inside a text block: characters [Start, Start + Length) go to Target.</summary>
    internal struct LinkSpan
    {
        public int Start, Length;
        public string Target;
    }

    /// <summary>
    /// One piece of a document, stacked top to bottom: a paragraph, heading, list item, code block, rule, table or PDF
    /// page. Measured lazily (only the blocks scrolled to), so long documents open at once.
    /// </summary>
    internal abstract class Block
    {
        /// <summary>Space above, in unzoomed DIPs.</summary>
        public double SpaceBefore;
        /// <summary>A heading's anchor ("#section" links).</summary>
        public string Anchor;

        /// <summary>The block's height (space above included) at <paramref name="c"/>'s width and zoom.</summary>
        public abstract double Measure(Ctx c);
        /// <summary>Draws it with its top (space above included) at (x, y); <paramref name="height"/> is what <see cref="Measure"/> said.</summary>
        public abstract void Draw(Ctx c, List<DrawOp> ops, double x, double y, double height);
        /// <summary>The link under (x, y), relative to the block's top-left, or null.</summary>
        public virtual string LinkAt(Ctx c, double x, double y) => null;
    }

    /// <summary>
    /// Styled, wrapped text: a paragraph, heading, list item, quote line or code block (the host lays it out, so it stays
    /// sharp at any zoom). Optional bullet, indent, background panel and quote bars.
    /// </summary>
    internal sealed class TextBlock : Block
    {
        public string Text = "";
        public List<TextRun> Runs;
        public List<LinkSpan> Links;
        public double Size = 13;
        public bool Bold, Italic, Mono;
        public uint Color = 0xFFDDE3EE;
        /// <summary>Left indent (unzoomed DIPs); a bullet sits just left of it.</summary>
        public double Indent;
        public string Bullet;
        /// <summary>A panel behind the text (code blocks), with this inner padding.</summary>
        public uint Background;
        public double Padding;
        /// <summary>Nested quote levels: a bar for each, at the left.</summary>
        public int QuoteLevel;
        /// <summary>A line under it (big headings).</summary>
        public bool RuleBelow;

        private double TextWidth(Ctx c) => Math.Max(20, c.Width - (Indent + 2 * Padding) * c.Zoom);
        private double FontSize(Ctx c) => Size * c.Zoom;

        public override double Measure(Ctx c)
        {
            double h;
            if (Text.Length == 0) h = FontSize(c) * 1.4;
            else
            {
                var (_, measured) = c.Plugin.MeasureText(Text, Runs, FontSize(c), TextWidth(c), Bold, Italic, Mono);
                h = measured > 0 ? Math.Ceiling(measured) : FontSize(c) * 1.4;
            }
            return (SpaceBefore + 2 * Padding + (RuleBelow ? 8 : 0)) * c.Zoom + h;
        }

        public override void Draw(Ctx c, List<DrawOp> ops, double x, double y, double height)
        {
            double z = c.Zoom;
            double top = y + SpaceBefore * z, bodyH = height - SpaceBefore * z - (RuleBelow ? 8 * z : 0);
            if (Background != 0)
                ops.Add(DrawOp.RoundRect((float)(x + Indent * z), (float)top, (float)(c.Width - Indent * z), (float)bodyH, (float)(4 * z), Background));
            for (int q = 0; q < QuoteLevel; q++)
                ops.Add(DrawOp.Rect((float)(x + (q * 16 + 2) * z), (float)top, (float)Math.Max(1, 3 * z), (float)bodyH, 0x60A0B4D8));
            double tx = x + (Indent + Padding) * z, ty = top + Padding * z;
            if (Bullet != null)
                ops.Add(DrawOp.RichText(Bullet, null, (float)(tx - 18 * z), (float)ty, (float)(18 * z), (float)(FontSize(c) * 1.6), (float)FontSize(c), 0xFF9AA6BC, align: 1));
            if (Text.Length > 0)
                ops.Add(DrawOp.RichText(Text, Runs, (float)tx, (float)ty, (float)TextWidth(c), (float)(bodyH - 2 * Padding * z + 2), (float)FontSize(c), Color, Bold, Italic, Mono));
            if (RuleBelow)
                ops.Add(DrawOp.Rect((float)x, (float)(top + bodyH + 3 * z), (float)c.Width, 1, 0x40FFFFFF));
        }

        public override string LinkAt(Ctx c, double x, double y)
        {
            if (Links == null || Links.Count == 0) return null;
            double z = c.Zoom;
            int i = c.Plugin.HitTestText(Text, Runs, FontSize(c), TextWidth(c), x - (Indent + Padding) * z, y - (SpaceBefore + Padding) * z, Bold, Italic, Mono);
            if (i < 0) return null;
            foreach (var l in Links) if (i >= l.Start && i < l.Start + l.Length) return l.Target;
            return null;
        }
    }

    /// <summary>A horizontal rule (Markdown's ---).</summary>
    internal sealed class RuleBlock : Block
    {
        public override double Measure(Ctx c) => (SpaceBefore + 14) * c.Zoom;
        public override void Draw(Ctx c, List<DrawOp> ops, double x, double y, double height) =>
            ops.Add(DrawOp.Rect((float)x, (float)(y + (SpaceBefore + 7) * c.Zoom), (float)c.Width, 1, 0x50FFFFFF));
    }

    /// <summary>A Markdown table: equal columns (a header row in bold on a band), cells wrapped, a grid between them.</summary>
    internal sealed class TableBlock : Block
    {
        public sealed class Cell { public string Text = ""; public List<TextRun> Runs; public List<LinkSpan> Links; public int Align; }
        public readonly List<List<Cell>> Rows = new List<List<Cell>>();
        public bool HasHeader;
        public double Size = 12.5;
        private const double Pad = 6;

        private int Columns => Math.Max(1, Rows.Count == 0 ? 1 : Rows.Max(r => r.Count));
        private double ColWidth(Ctx c) => c.Width / Columns;
        private double CellTextWidth(Ctx c) => Math.Max(10, ColWidth(c) - 2 * Pad * c.Zoom);

        private double CellHeight(Ctx c, Cell cell, bool bold)
        {
            if (cell.Text.Length == 0) return Size * c.Zoom * 1.4;
            var (_, h) = c.Plugin.MeasureText(cell.Text, cell.Runs, Size * c.Zoom, CellTextWidth(c), bold);
            return h > 0 ? Math.Ceiling(h) : Size * c.Zoom * 1.4;
        }

        private List<double> RowHeights(Ctx c) =>
            Rows.Select((r, i) => (r.Count == 0 ? Size * c.Zoom * 1.4 : r.Max(cell => CellHeight(c, cell, HasHeader && i == 0))) + 2 * Pad * c.Zoom).ToList();

        // Heights are asked for on every draw; the plugin caches Measure, but rows are needed for drawing too.
        private (double width, double zoom) _rowsFor;
        private List<double> _rows;

        private List<double> Rows_(Ctx c)
        {
            if (_rows == null || _rowsFor != (c.Width, c.Zoom)) { _rows = RowHeights(c); _rowsFor = (c.Width, c.Zoom); }
            return _rows;
        }

        public override double Measure(Ctx c) => SpaceBefore * c.Zoom + Rows_(c).Sum() + 1;

        public override void Draw(Ctx c, List<DrawOp> ops, double x, double y, double height)
        {
            var rows = Rows_(c);
            double z = c.Zoom, top = y + SpaceBefore * z, total = rows.Sum(), cw = ColWidth(c);
            if (HasHeader && rows.Count > 0) ops.Add(DrawOp.Rect((float)x, (float)top, (float)c.Width, (float)rows[0], 0x22FFFFFF));
            double ry = top;
            for (int r = 0; r < Rows.Count; r++)
            {
                for (int k = 0; k < Rows[r].Count; k++)
                {
                    var cell = Rows[r][k];
                    if (cell.Text.Length > 0)
                        ops.Add(DrawOp.RichText(cell.Text, cell.Runs, (float)(x + k * cw + Pad * z), (float)(ry + Pad * z), (float)CellTextWidth(c), (float)(rows[r] - Pad * z),
                                                (float)(Size * z), 0xFFDDE3EE, bold: HasHeader && r == 0, align: cell.Align));
                }
                ops.Add(DrawOp.Rect((float)x, (float)ry, (float)c.Width, 1, 0x40FFFFFF));
                ry += rows[r];
            }
            ops.Add(DrawOp.Rect((float)x, (float)ry, (float)c.Width, 1, 0x40FFFFFF));
            for (int k = 0; k <= Columns; k++) ops.Add(DrawOp.Rect((float)(x + Math.Min(k * cw, c.Width - 1)), (float)top, 1, (float)total, 0x40FFFFFF));
        }

        public override string LinkAt(Ctx c, double x, double y)
        {
            var rows = Rows_(c);
            double z = c.Zoom, ry = SpaceBefore * z, cw = ColWidth(c);
            for (int r = 0; r < Rows.Count; r++, ry += rows[r - 1])
            {
                if (y < ry || y >= ry + rows[r]) continue;
                int k = (int)(x / cw);
                if (k < 0 || k >= Rows[r].Count) return null;
                var cell = Rows[r][k];
                if (cell.Links == null) return null;
                int i = c.Plugin.HitTestText(cell.Text, cell.Runs, Size * z, CellTextWidth(c), x - k * cw - Pad * z, y - ry - Pad * z, HasHeader && r == 0);
                foreach (var l in cell.Links) if (i >= l.Start && i < l.Start + l.Length) return l.Target;
                return null;
            }
            return null;
        }
    }
}
