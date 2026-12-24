using System.Linq;
using InfiniDesktop.Folder;
using InfiniDesktop.Navigation;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 32 (docs/phase32-data-safety-decisions.md): a desktop's layout file changed outside this program (another
    /// computer's version arrived through a sync tool, or a file that couldn't be opened now can). What's shown is reopened
    /// from the file, so the next save here doesn't write an old layout over the new one.
    ///
    /// Only when it's safe: nothing unsaved here (the source doesn't ask otherwise), no gesture or transition under way.
    /// If it can't be done now, the source asks again at its next check (every 30 s). Until then a save here keeps the other
    /// version aside (FolderCanvasSource.SaveNow), so nothing is lost either way.
    /// </summary>
    internal sealed partial class AppController
    {
        private void OnLayoutChangedOutside(FolderCanvasSource source)
        {
            if (_disposed) return;
            foreach (var view in _views.ToArray())
            {
                if (view.Source == source)
                {
                    WithView(view, () => ReloadDesktop(source));
                    return;
                }
                if (view.Portals.Any(p => p.Source == source))
                {
                    WithView(view, () =>
                    {
                        if (_transition != null || GestureUnderway() || !OwnsDesktop(_v)) return;
                        Log.Info($"Reloading the portals of {_currentFolder}: a layout shown in one changed outside this program");
                        ClosePortals();
                        _v.SkippedPortals.Clear();
                        LoadPortals();
                        Invalidate();
                    });
                    return;
                }
                if (view.Preview?.Source == source)
                {
                    WithView(view, () =>
                    {
                        if (_transition != null) return;
                        DisposePreview();
                        CreatePreview(); // the next desktop, from its new layout
                        Invalidate();
                    });
                    return;
                }
            }
        }

        /// <summary>The active view's desktop, opened again from its files, looking where it was.</summary>
        private void ReloadDesktop(FolderCanvasSource source)
        {
            if (_source != source || source.HasUnsavedChanges) return; // asked again later
            // Every monitor showing it shares the one live desktop, so they all reopen it together: the one that owns it
            // first (it opens the new copy), then the others (they join that copy; the last to leave closes the old one).
            var views = SameDesktop(_v).OrderByDescending(v => v.Owner).ToList();
            bool busy = false;
            foreach (var view in views) WithView(view, () => busy |= _transition != null || GestureUnderway());
            if (busy) return;
            _staleSource = source;
            try
            {
                foreach (var view in views)
                    WithView(view, () => NavigateTo(_currentFolder, TransitionKind.Forward, reload: true));
            }
            finally { _staleSource = null; }
        }

        /// <summary>The desktop being replaced during a reload: no view joins it (<see cref="ViewShowing"/>).</summary>
        private FolderCanvasSource _staleSource;
    }
}
