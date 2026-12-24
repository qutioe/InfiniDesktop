using System;
using System.Collections.Generic;
using InfiniDesktop.PluginSdk;

namespace InfiniDesktop.Plugins
{
    /// <summary>
    /// A plugin's text to measure or hit-test (measureText A4; Phase 22 hitTestText), cleaned up: bounded length and size,
    /// spans inside the text. Laid out exactly as <see cref="Rendering.CanvasRenderer"/> draws a Text op.
    /// </summary>
    internal sealed class PluginText
    {
        public string Text = "";
        public double Size = 12, MaxWidth;
        public bool Bold, Italic, Mono;
        public List<TextRun> Runs;

        public static PluginText From(PluginMessage m)
        {
            string text = m.Text ?? "";
            if (text.Length > PluginHost.MaxMeasureChars) text = text.Substring(0, PluginHost.MaxMeasureChars);
            return new PluginText
            {
                Text = text,
                Size = double.IsNaN(m.FontSize) || m.FontSize <= 0 ? 12 : Math.Min(200, m.FontSize),
                MaxWidth = double.IsNaN(m.MaxWidth) || m.MaxWidth <= 0 ? 0 : Math.Min(100000, m.MaxWidth),
                Bold = m.Bold, Italic = m.Italic, Mono = m.Mono,
                Runs = DisplayListSanitizer.SanitizeRuns(m.Runs, text.Length),
            };
        }
    }
}
