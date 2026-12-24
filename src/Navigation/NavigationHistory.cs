using System;
using System.Collections.Generic;

namespace InfiniDesktop.Navigation
{
    /// <summary>
    /// Back/forward history of visited desktops, like a browser's or Explorer's (Phase 3 draft D12). Separate from the
    /// breadcrumb, which always shows the real folder path (D6). Every navigation except a history step records the folder
    /// being left and clears "forward". Stepping back/forward skips folders that no longer exist.
    /// Fullscreen portals aren't navigation (P6) and don't appear here.
    /// </summary>
    internal sealed class NavigationHistory
    {
        public const int MaxEntries = 50;

        private readonly List<string> _back = new List<string>();    // most recent last
        private readonly List<string> _forward = new List<string>(); // next forward step last

        /// <summary>Overridable for tests.</summary>
        public Func<string, bool> Exists = System.IO.Directory.Exists;

        public bool CanGoBack => _back.Count > 0;
        public bool CanGoForward => _forward.Count > 0;
        public IReadOnlyList<string> BackEntries => _back;
        public IReadOnlyList<string> ForwardEntries => _forward;

        /// <summary>A normal navigation away from <paramref name="leaving"/> (wheel, breadcrumb, Backspace, portal "Go to"…).</summary>
        public void Visited(string leaving)
        {
            if (string.IsNullOrEmpty(leaving)) return;
            if (_back.Count == 0 || !NavigationModel.Same(_back[_back.Count - 1], leaving)) _back.Add(leaving);
            if (_back.Count > MaxEntries) _back.RemoveAt(0);
            _forward.Clear();
        }

        /// <summary>The folder to go back to from <paramref name="current"/>, or null. Moves <paramref name="current"/> to forward.</summary>
        public string Back(string current) => Step(_back, _forward, current);

        /// <summary>The folder to go forward to, or null. Moves <paramref name="current"/> to back.</summary>
        public string Forward(string current) => Step(_forward, _back, current);

        private string Step(List<string> from, List<string> to, string current)
        {
            while (from.Count > 0)
            {
                string target = from[from.Count - 1];
                from.RemoveAt(from.Count - 1);
                if (!Exists(target) || NavigationModel.Same(target, current)) continue; // deleted/renamed since, or a no-op
                if (!string.IsNullOrEmpty(current)) to.Add(current);
                if (to.Count > MaxEntries) to.RemoveAt(0);
                return target;
            }
            return null;
        }
    }
}
