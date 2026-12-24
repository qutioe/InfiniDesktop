using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Shell;

namespace InfiniDesktop
{
    /// <summary>
    /// Per-desktop pan modes (design doc §2; Phase 11, docs/phase11-pan-modes-decisions.md): free, locked to one axis, or
    /// locked and paged. Set from the empty-canvas menu or the control surface's Settings tab; saved with the desktop.
    /// </summary>
    internal sealed partial class AppController
    {
        private const int CmdPanMode = ShellContextMenu.FirstCustomId + 160,   // + index into PanPolicy.ModeNames (0..5)
                          CmdPageSize = ShellContextMenu.FirstCustomId + 166;  // + index into PanPolicy.PagePresets

        /// <summary>The current desktop's mode, onto the main camera (after its layout is loaded).</summary>
        private void ApplyPanPolicy() => _camera.Policy = _source?.Pan ?? PanPolicy.Free;

        public PanPolicy CurrentPan => _camera.Policy;

        /// <summary>
        /// Changes this desktop's pan mode. Page 0 is where the view is right now, so turning paging on (or changing the page
        /// size) never moves what you're looking at.
        /// </summary>
        public void SetPanMode(PanAxis axis, double pageFraction)
        {
            if (_source == null) return;
            var (x, y) = _camera.Destination;
            var p = axis == PanAxis.Free ? PanPolicy.Free
                  : new PanPolicy { Axis = axis, PageFraction = Math.Max(0, pageFraction), OriginX = x, OriginY = y };
            _source.Pan = p;
            _camera.Policy = p;
            Log.Info($"Pan mode: {axis}{(p.Paged ? $", pages of {p.PageFraction:0.##} screen" : "")}");
            Invalidate();
            NotifySurfaceState();
        }

        private IEnumerable<MenuEntry> PanMenuEntries()
        {
            if (_source == null) yield break;
            var p = _camera.Policy;
            var entries = PanPolicy.ModeNames.Select((name, i) => MenuEntry.Item(CmdPanMode + i, name, i == p.ModeIndex)).ToList();
            if (p.Paged)
            {
                entries.Add(MenuEntry.Separator);
                entries.Add(MenuEntry.Sub("Page size", PanPolicy.PagePresets.Select((s, i) =>
                    MenuEntry.Item(CmdPageSize + i, s.name, Math.Abs(s.fraction - p.PageFraction) < 0.001)).ToArray()));
            }
            yield return MenuEntry.Sub("Panning", entries.ToArray());
        }

        /// <summary>Picks mode <paramref name="index"/> of <see cref="PanPolicy.ModeNames"/>, keeping the page size if already paged.</summary>
        public void SetPanModeIndex(int index)
        {
            var (axis, paged) = PanPolicy.Mode(index);
            var p = _camera.Policy;
            SetPanMode(axis, paged ? (p.Paged ? p.PageFraction : PanPolicy.DefaultPage) : 0);
        }

        /// <summary>Runs a Panning menu command. True if it was one.</summary>
        private bool RunPanCommand(int id)
        {
            var p = _camera.Policy;
            if (id >= CmdPanMode && id < CmdPanMode + PanPolicy.ModeNames.Length) { SetPanModeIndex(id - CmdPanMode); return true; }
            if (id >= CmdPageSize && id < CmdPageSize + PanPolicy.PagePresets.Length)
            {
                if (p.Paged) SetPanMode(p.Axis, PanPolicy.PagePresets[id - CmdPageSize].fraction);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Keyboard on a paged desktop (or fullscreen portal onto one): the arrow keys turn one page in a paged direction;
        /// Page Up / Page Down along the paged axis (vertically when paged both ways). True if the key was used.
        /// </summary>
        private bool PanKey(int vk)
        {
            if (_transition != null) return false;
            // A fullscreen portal covers the desktop: the keys page the portal (its own desktop's mode), not what's hidden.
            var portal = _portals.FirstOrDefault(x => x.Fullscreen);
            var camera = portal?.Camera ?? _camera;
            var p = camera.Policy;
            if (!p.Paged) return false;
            const int VK_PRIOR = 0x21, VK_NEXT = 0x22, VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28;
            bool horizontal; int dir;
            switch (vk)
            {
                case VK_PRIOR: horizontal = !p.PagesY; dir = -1; break;
                case VK_NEXT: horizontal = !p.PagesY; dir = 1; break;
                case VK_LEFT: horizontal = true; dir = -1; break;
                case VK_RIGHT: horizontal = true; dir = 1; break;
                case VK_UP: horizontal = false; dir = -1; break;
                case VK_DOWN: horizontal = false; dir = 1; break;
                default: return false;
            }
            if (!camera.Page(horizontal, dir)) return false;
            if (portal != null) { portal.ContentStale = true; SavePortals(); }
            Invalidate();
            return true;
        }
    }
}
