using System;
using System.Collections.Generic;

namespace InfiniDesktop
{
    /// <summary>
    /// #75 (Phase 35): short messages the user should see, not only the log: a layout that couldn't be read, another
    /// computer's version kept aside, settings that couldn't be opened, a plugin that stopped. Shown quietly at the bottom
    /// of the canvas for a few seconds (AppController), and logged. Any thread may post; the same text isn't repeated
    /// while it's still showing.
    /// </summary>
    internal static class Notices
    {
        /// <summary>How long one shows.</summary>
        public static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(10);
        public const int MaxShown = 3;

        private static readonly object Gate = new object();
        private static readonly List<(string text, DateTime until)> Shown = new List<(string, DateTime)>();

        /// <summary>Raised (on the posting thread) when a new notice arrives.</summary>
        public static event Action Posted;

        public static void Post(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            Log.Info("Notice: " + text);
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                Shown.RemoveAll(n => n.until <= now);
                if (Shown.Exists(n => n.text == text)) return;
                Shown.Add((text, now + ShowFor));
                while (Shown.Count > MaxShown) Shown.RemoveAt(0);
            }
            Posted?.Invoke();
        }

        /// <summary>The notices showing now, oldest first, and when the next one ends (null: none showing).</summary>
        public static (List<string> texts, DateTime? nextEnd) Current()
        {
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                Shown.RemoveAll(n => n.until <= now);
                DateTime? next = null;
                foreach (var n in Shown) if (next == null || n.until < next) next = n.until;
                return (Shown.ConvertAll(n => n.text), next);
            }
        }

        /// <summary>For tests.</summary>
        internal static void Clear() { lock (Gate) Shown.Clear(); }
    }
}
