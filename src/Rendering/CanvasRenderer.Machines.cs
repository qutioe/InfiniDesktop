using System;
using System.Collections.Generic;
using System.Numerics;
using InfiniDesktop.Canvas;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Phase 16 (#50, docs/phase16-machine-areas-decisions.md): a machine area's header, just above the zone: an online
    /// dot, the name, the health line, and while a copy runs its progress with a ✕. Files dragged over it light it up.
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        /// <summary>A machine area's state: online, and the text after its name ("CPU 12% · …", "offline", …).</summary>
        public Func<Zone, (bool online, string text)> MachineStatus { get; set; }

        private IDWriteTextFormat _machineName, _machineText, _machineRight;
        private readonly Dictionary<string, float> _machineNameWidths = new Dictionary<string, float>(), _machineRightWidths = new Dictionary<string, float>();

        private void EnsureMachineFormats()
        {
            if (_machineName != null) return;
            _machineName = _dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, 11f);
            _machineName.WordWrapping = WordWrapping.NoWrap;
            _machineName.ParagraphAlignment = ParagraphAlignment.Center;
            _machineText = _dwrite.CreateTextFormat("Segoe UI", 10.5f);
            _machineText.WordWrapping = WordWrapping.NoWrap;
            _machineText.ParagraphAlignment = ParagraphAlignment.Center;
            _machineText.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis);
            _machineRight = _dwrite.CreateTextFormat("Segoe UI", 10.5f);
            _machineRight.WordWrapping = WordWrapping.NoWrap;
            _machineRight.ParagraphAlignment = ParagraphAlignment.Center;
            _machineRight.TextAlignment = TextAlignment.Trailing;
            _machineRight.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis);
        }

        private float MachineNameWidth(string name) => TextWidth(name, _machineName, _machineNameWidths);

        /// <summary>A text's drawn width, measured once (headers redraw every frame while a copy runs).</summary>
        private float TextWidth(string text, IDWriteTextFormat format, Dictionary<string, float> cache)
        {
            if (cache.TryGetValue(text, out float w)) return w;
            using (var layout = _dwrite.CreateTextLayout(text, format, 4000f, 20f)) w = layout.Metrics.WidthIncludingTrailingWhitespace;
            if (cache.Count > 256) cache.Clear();
            cache[text] = w;
            return w;
        }

        private void DrawMachineHeader(ID2D1RenderTarget rt, Zone z)
        {
            EnsureMachineFormats();
            var r = ToRect(ZoneSet.MachineHeaderRect(z));
            var (online, text) = MachineStatus?.Invoke(z) ?? (false, "");
            bool hot = Zones?.MachineDropTarget == z;
            var shape = new RoundedRectangle(r, 5, 5);
            _brush.Color = hot ? new Color4(0.30f, 0.50f, 0.95f, 0.45f) : new Color4(0.05f, 0.06f, 0.09f, 0.55f);
            rt.FillRoundedRectangle(shape, _brush);
            if (hot) { _brush.Color = EditAccent; rt.DrawRoundedRectangle(shape, _brush, 1.5f); }

            float x = r.X + 8, cy = r.Y + r.Height / 2;
            _brush.Color = online ? new Color4(0.36f, 0.82f, 0.47f, 1f) : new Color4(0.55f, 0.57f, 0.62f, 1f);
            rt.FillEllipse(new Ellipse(new Vector2(x + 3.5f, cy), 3.5f, 3.5f), _brush);
            x += 13;

            string name = z.Name ?? z.Computer;
            float nameW = Math.Min(MachineNameWidth(name), Math.Max(0, r.Right - x - 8));
            _brush.Color = new Color4(1f, 1f, 1f, online ? 0.95f : 0.6f);
            rt.DrawText(name, _machineName, new Rect(x, r.Y, nameW + 1, r.Height), _brush);
            x += nameW + 10;

            float right = r.Right - 6;
            if (z.Copy.Active)
            {
                // ✕ to cancel, the progress text left of it, and a thin bar along the header's foot.
                var cancel = ToRect(ZoneSet.MachineCancelRect(z));
                _brush.Color = new Color4(1f, 1f, 1f, 0.8f);
                float ccx = cancel.X + cancel.Width / 2, ccy = cancel.Y + cancel.Height / 2;
                rt.DrawLine(new Vector2(ccx - 3.5f, ccy - 3.5f), new Vector2(ccx + 3.5f, ccy + 3.5f), _brush, 1.4f);
                rt.DrawLine(new Vector2(ccx - 3.5f, ccy + 3.5f), new Vector2(ccx + 3.5f, ccy - 3.5f), _brush, 1.4f);
                right = cancel.X - 4;
                string progress = z.Copy.Text ?? "";
                bool failed = z.Copy.Failed;
                // Its own width, at most 70 % of the room (a long "Not copied: …" is trimmed); the health line gets the rest.
                float measured = TextWidth(progress, _machineRight, _machineRightWidths);
                float pw = Math.Min(measured + 2, Math.Max(0, (right - x) * 0.7f));
                _brush.Color = failed ? new Color4(1f, 0.62f, 0.58f, 0.95f) : new Color4(0.75f, 0.85f, 1f, 0.95f);
                rt.DrawText(progress, _machineRight, new Rect(right - pw, r.Y, pw, r.Height), _brush);
                right -= pw + 8;
                float fraction = (float)Math.Max(0, Math.Min(1, z.Copy.Progress));
                _brush.Color = failed ? new Color4(0.95f, 0.45f, 0.40f, 0.9f) : new Color4(0.45f, 0.65f, 1f, 0.9f);
                rt.FillRectangle(new Rect(r.X + 4, r.Bottom - 2.5f, (r.Width - 8) * fraction, 2f), _brush);
            }

            string line = hot ? $"Drop to copy to {z.Computer}" : text;
            if (!string.IsNullOrEmpty(line) && right - x > 12)
            {
                _brush.Color = new Color4(1f, 1f, 1f, hot ? 0.95f : 0.55f);
                rt.DrawText(line, _machineText, new Rect(x, r.Y, right - x, r.Height), _brush);
            }
        }

        private void DisposeMachineResources()
        {
            _machineName?.Dispose();
            _machineText?.Dispose();
            _machineRight?.Dispose();
        }
    }
}
