using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;
using InfiniDesktop.Backgrounds;
using InfiniDesktop.Folder;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Backgrounds (design doc §10, Phase 8; docs/phase8-backgrounds-decisions.md): which one applies to a desktop (its
    /// own, or the global default), decoding images off the UI thread, and the editor.
    /// </summary>
    internal sealed partial class AppController
    {
        /// <summary>Largest side a background image is decoded at (enough for a 4K screen at Fill).</summary>
        private const int MaxBackgroundPixels = 4096;

        /// <summary>Decoded pictures (key = file + timestamp), with when each was last asked for. Bounded by size.</summary>
        private readonly Dictionary<string, (IconPixels pixels, long used)> _backgroundPixels = new Dictionary<string, (IconPixels, long)>(StringComparer.OrdinalIgnoreCase);
        private long _backgroundUse;
        private const long MaxBackgroundBytes = 256L * 1024 * 1024;
        private readonly HashSet<string> _backgroundDecoding = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // While the editor is open, what it shows is applied live without being saved.
        private bool _bgPreviewing;
        private BackgroundRecord _bgPreviewDesktop, _bgPreviewDefault;
        private FolderCanvasSource _bgEditing; // the desktop the editor was opened for
        private MonitorRecord _bgEditingMonitor;    // #14: or the monitor
        private BackgroundRecord _bgPreviewMonitor;
        private double _bgPreviewGrid;

        /// <summary>What a desktop shows: its own background, or the default (B7), with the image decoded or on its way.</summary>
        /// <param name="monitor">#14: a monitor's own background, if it has one, comes before the desktop's.</param>
        private ResolvedBackground ResolveBackground(FolderCanvasSource source, MonitorRecord monitor = null)
        {
            var mine = monitor == null ? null : _bgPreviewing && monitor == _bgEditingMonitor ? _bgPreviewMonitor : monitor.Background;
            if (mine?.Kind == BackgroundRecord.Default) mine = null; // "as usual": the desktop's
            var own = mine ?? (_bgPreviewing && source != null && source == _bgEditing ? _bgPreviewDesktop : source?.SavedBackground);
            var fallback = _bgPreviewing ? _bgPreviewDefault : _settings.DefaultBackground;
            // A "Default" record only overrides the grid; the picture or colour still comes from the default (B5b).
            var visual = own != null && own.Kind != BackgroundRecord.Default ? own : fallback;
            var rec = (visual ?? new BackgroundRecord()).Copy().Sanitized();
            double grid = own?.GridOpacity ?? (_bgPreviewing ? _bgPreviewGrid : _settings.GridOpacity);
            var resolved = new ResolvedBackground
            {
                ColourArgb = (rec.Kind == BackgroundRecord.Windows ? WindowsWallpaper.Colour() : null) ?? BackgroundRecord.ParseColour(rec.ColourHex) ?? 0xFF131519,
                Settings = rec,
                GridOpacity = grid,
            };
            string path = rec.Kind == BackgroundRecord.Image ? BackgroundImages.PathOf(rec.ImageFile)
                        : rec.Kind == BackgroundRecord.Windows ? WindowsWallpaper.Path() : null;
            if (path != null)
            {
                string key;
                try { key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks; } catch { key = null; }
                if (key != null)
                {
                    resolved.ImageKey = key;
                    if (_backgroundPixels.TryGetValue(key, out var cached))
                    {
                        resolved.Pixels = cached.pixels;
                        _backgroundPixels[key] = (cached.pixels, ++_backgroundUse);
                    }
                    else DecodeBackground(path, key);
                }
            }
            return resolved;
        }

        private void DecodeBackground(string path, string key)
        {
            if (!_backgroundDecoding.Add(key)) return;
            Task.Run(() =>
            {
                IconPixels pixels = null;
                try { pixels = ImageFiles.Decode(path, MaxBackgroundPixels); }
                catch (Exception ex) { Log.Info($"Background image {path} unreadable: {ex.Message}"); }
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    _backgroundDecoding.Remove(key);
                    if (pixels == null) return;
                    _backgroundPixels[key] = (pixels, ++_backgroundUse);
                    TrimBackgroundCache();
                    ApplyBackgrounds(); // every monitor's view
                }), DispatcherPriority.Background);
            });
        }

        /// <summary>Keeps decoded pictures under <see cref="MaxBackgroundBytes"/>, dropping the least recently used ones that aren't on screen.</summary>
        private void TrimBackgroundCache()
        {
            var onScreen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_renderer?.DesktopBackground?.ImageKey is string k) onScreen.Add(k);
            foreach (var p in _portals) if (p.Background?.ImageKey is string pk) onScreen.Add(pk);
            long total = 0;
            foreach (var v in _backgroundPixels.Values) total += v.pixels.Bgra.LongLength;
            while (total > MaxBackgroundBytes)
            {
                string oldest = null; long oldestUse = long.MaxValue;
                foreach (var kv in _backgroundPixels) if (!onScreen.Contains(kv.Key) && kv.Value.used < oldestUse) { oldest = kv.Key; oldestUse = kv.Value.used; }
                if (oldest == null) break; // everything left is on screen
                total -= _backgroundPixels[oldest].pixels.Bgra.LongLength;
                _backgroundPixels.Remove(oldest);
            }
        }

        /// <summary>Re-resolves the backgrounds on screen (the desktop, its portals) after a change.</summary>
        /// <summary>Every monitor's view (#14): their desktops' backgrounds, or their own.</summary>
        private void ApplyBackgrounds()
        {
            if (_views.Count == 0) { ApplyBackgroundsHere(); return; }
            foreach (var view in _views.ToArray()) WithView(view, ApplyBackgroundsHere);
        }

        private void ApplyBackgroundsHere()
        {
            if (_renderer == null) return;
            _renderer.GlobalGridOpacity = _bgPreviewing ? _bgPreviewGrid : _settings.GridOpacity;
            _renderer.DesktopBackground = _source != null ? ResolveBackground(_source, _v.Record) : null;
            foreach (var p in _portals) { p.Background = ResolveBackground(p.Source); p.ContentStale = true; }
            Invalidate();
        }

        /// <summary>Windows' wallpaper changed: a default that follows it needs the new picture.</summary>
        private void OnWindowsWallpaperChanged()
        {
            if (_settings.DefaultBackground?.Kind == BackgroundRecord.Windows) ApplyBackgrounds();
        }

        // ───────────────────────── Editing (B6) ─────────────────────────

        /// <summary>
        /// Opens the background editor for this desktop or for the default. Changes show live; OK saves them, Cancel puts
        /// back what was there.
        /// </summary>
        public void EditBackground(bool global)
        {
            if (!global && _source == null) return;
            var source = _source; // a navigation while the dialog is open must not redirect the edit
            var own = global ? _settings.DefaultBackground : source.SavedBackground;
            // The view's centre: where a newly placed canvas image is centred.
            var anchor = (_camera.X + _camera.ViewWidth / 2, _camera.Y + _camera.ViewHeight / 2);
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks must reach the dialog
            _bgPreviewing = true;
            _bgPreviewDefault = _settings.DefaultBackground;
            _bgEditing = source;
            _bgPreviewDesktop = global ? source?.SavedBackground : own;
            _bgPreviewGrid = _settings.GridOpacity;
            try
            {
                var editor = new Surface.BackgroundEditorWindow(global, own?.Copy(), _settings.GridOpacity, anchor, (rec, grid) =>
                {
                    if (global) { _bgPreviewDefault = rec; _bgPreviewGrid = grid; }
                    else _bgPreviewDesktop = rec;
                    ApplyBackgrounds();
                });
                if (editor.ShowDialog() == true)
                {
                    if (global)
                    {
                        _settings.DefaultBackground = editor.Result;
                        _settings.GridOpacity = editor.GlobalGrid;
                        _settings.Save();
                    }
                    else source.BackgroundChanged(editor.Result);
                    Log.Info($"Background of {(global ? "all desktops" : _currentFolder)}: {editor.Result?.Kind ?? "the default"}");
                }
            }
            finally
            {
                _bgPreviewing = false;
                _claimsSuspended = suspended;
                ApplyBackgrounds();
            }
        }
    

        /// <summary>#14: the focused monitor's own background (not the main monitor's: that one shows its desktops' own).</summary>
        public void EditMonitorBackground()
        {
            var rec = _v.Record;
            if (rec == null) return;
            var anchor = (_camera.X + _camera.ViewWidth / 2, _camera.Y + _camera.ViewHeight / 2);
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // clicks must reach the dialog
            _bgPreviewing = true;
            _bgPreviewDefault = _settings.DefaultBackground;
            _bgPreviewGrid = _settings.GridOpacity;
            _bgEditing = null;
            _bgEditingMonitor = rec;
            _bgPreviewMonitor = rec.Background;
            try
            {
                var editor = new Surface.BackgroundEditorWindow(false, rec.Background?.Copy(), _settings.GridOpacity, anchor, (r, grid) =>
                {
                    _bgPreviewMonitor = r;
                    ApplyBackgrounds();
                });
                if (editor.ShowDialog() == true)
                {
                    rec.Background = editor.Result?.Kind == BackgroundRecord.Default ? null : editor.Result;
                    _settings.Save();
                    Log.Info($"Background of {_v.Label}: {rec.Background?.Kind ?? "its desktops' own"}");
                }
            }
            finally
            {
                _bgPreviewing = false;
                _bgEditingMonitor = null;
                _claimsSuspended = suspended;
                ApplyBackgrounds();
            }
        }
    }
}