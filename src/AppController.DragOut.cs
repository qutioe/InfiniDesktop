using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Native;
using InfiniDesktop.Portals;
using InfiniDesktop.Shell;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 20 (backlog #11, docs/phase20-drag-portals-decisions.md): canvas icons dragged where the canvas isn't.
    ///   • Into a portal of a folder: the files move into that folder (Ctrl copies), and appear where they were dropped.
    ///   • Out to another program: as soon as the pointer is over another program's window, the icons go back to their
    ///     places and a Windows drag-and-drop of the files carries on from there (Explorer folders, mail, editors… take them
    ///     as from Explorer). Back over the canvas with the button still down, it's a canvas drag again.
    ///
    /// The drag-and-drop out needs care, because Windows never saw the canvas's press (the hook claims it):
    ///   1. a tiny, nearly invisible window of ours (<see cref="PressCatcher"/>) is put under the pointer and a marked press
    ///      is injected onto it (the hook lets it through), so Windows knows the button is down;
    ///   2. the drag-and-drop starts from that press, as in any program, with a plain file list (CF_HDROP);
    ///   3. the drop source asks the hook whether the button is still down, and the hook lets the release through to
    ///      Windows, so the drop happens where it was released.
    /// </summary>
    internal sealed partial class AppController
    {
        private bool _dragOutPending, _dragOutActive;
        private List<string> _dragOutPaths;
        private PressCatcher _pressCatcher;

        /// <summary>A canvas drag over a folder's portal: dropping moves the files into that folder (Ctrl copies).</summary>
        internal sealed class PortalDropTarget
        {
            public readonly Portal Portal;
            public PortalDropTarget(Portal portal) { Portal = portal; }
            public override bool Equals(object o) => o is PortalDropTarget p && p.Portal == Portal;
            public override int GetHashCode() => Portal.GetHashCode();
        }

        /// <summary>Icons dropped into a folder's portal: through Windows (its conflict questions, Ctrl+Z), placed where dropped.</summary>
        private void DropIntoPortal(Portal p, IReadOnlyList<CanvasItem> items, bool copy)
        {
            var paths = items.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing).Select(i => i.Path)
                             .Where(path => !string.Equals(System.IO.Path.GetDirectoryName(path)?.TrimEnd('\\'), p.Target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                                         && !p.Target.StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) // not into itself
                             .ToList();
            if (paths.Count == 0 || p.Source?.Folder == null) return;
            var (x, y) = ToScreenDip(_lastUpPoint.x, _lastUpPoint.y);
            var c = Portal.ContentRect(p.Frame(_camera.ViewWidth, _camera.ViewHeight));
            p.Source.ExpectArrivals(paths.Select(System.IO.Path.GetFileName), p.Camera.X + (x - c.X), p.Camera.Y + (y - c.Y)); // they appear where they were dropped
            if (!copy) CurrentVirtual?.ExpectDeletion(paths);
            Log.Info($"Drop of {paths.Count} item(s) into the portal onto {p.Target} ({(copy ? "copy" : "move")})");
            ShellFileOperations.MoveOrCopyAsync(paths, p.Target, copy);
        }

        // ───────────────────────── Out to other programs ─────────────────────────

        /// <summary>
        /// Another program's window is under the pointer (not the canvas on any monitor, not one of our own windows, nothing
        /// we take drops on): an icon drag there becomes a Windows drag-and-drop.
        /// </summary>
        private bool OutsideOurWindows(int sx, int sy)
        {
            var pt = new POINT { X = sx, Y = sy };
            if (SnapshotAt(pt, onTop: true) != null) return false;
            if (_interaction.OverlayDropTarget?.Invoke(sx, sy) != null) return false;
            IntPtr root = GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */);
            if (root == IntPtr.Zero) return false;
            GetWindowThreadProcessId(root, out uint pid);
            return pid != (uint)Process.GetCurrentProcess().Id;
        }

        /// <summary>Pointer moves during an icon drag (UI thread, from the hook's queue). True if the drag-out took the move.</summary>
        private bool DragOutMove(PointerEvent ev)
        {
            if (_dragOutActive) return true; // Windows' drag-and-drop has it
            if (_dragOutPending || ev.FromTouch || !_interaction.DraggingItems || !OutsideOurWindows(ev.X, ev.Y)) return false;
            if (!_interaction.DraggedItems.Any(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing)) return false; // plugins stay
            _dragOutPending = true;
            Later(StartDragOut, System.Windows.Threading.DispatcherPriority.Input); // a modal loop: never from inside the frame
            return true;
        }

        /// <summary>Step 1: the icons go home, the press catcher goes under the pointer, and the marked press is injected.</summary>
        private void StartDragOut()
        {
            _dragOutPending = false;
            if (!_interaction.DraggingItems || !_mouse.LeftDragging) return;
            var paths = _interaction.DraggedItems.Where(i => i.Kind == CanvasItemKind.File && i.Path != null && !i.Missing).Select(i => i.Path).ToList();
            if (paths.Count == 0) return;
            _interaction.ParkDrag(); // the icons go back where they were; Windows' cursor carries the drag from here
            Invalidate();
            Log.Info($"Drag out of {paths.Count} item(s) to another program");
            _dragOutActive = true;
            _mouse.PassLeftUp = true; // its release goes to Windows too: the drop happens right there
            _dragOutPaths = paths;
            if (_pressCatcher == null || _pressCatcher.IsDisposed)
            {
                _pressCatcher = new PressCatcher(DesktopMouseHook.DragOutPressMarker);
                _pressCatcher.Pressed += OnDragOutPress;
            }
            GetCursorPos(out POINT at);
            _pressCatcher.ShowAt(at.X, at.Y); // ours, under the pointer: the injected press lands on it, not on the other program
            InjectLeft(down: true);
            // A safety net: if the press never reaches the catcher (the pointer raced off it), the drag simply ends.
            var waiting = paths;
            var net = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            net.Tick += (s, e) =>
            {
                net.Stop();
                if (_dragOutPaths != waiting) return; // it arrived
                _dragOutPaths = null;
                _pressCatcher.HideNow();
                Log.Info("Drag out: the press never arrived");
                FinishDragOut(null, null);
            };
            net.Start();
        }

        /// <summary>Step 2, inside the injected press (the catcher is already hidden): the drag-and-drop itself.</summary>
        private void OnDragOutPress()
        {
            if (_dragOutPaths == null) return;
            var paths = _dragOutPaths;
            _dragOutPaths = null;
            var source = new HookDropSource(
                buttonDown: () => _mouse.LeftDragging,
                overCanvas: () => GetCursorPos(out POINT p) && !OutsideOurWindows(p.X, p.Y));
            uint? effect = DragOut.Run(_pressCatcher.Handle, paths, source);
            FinishDragOut(source, effect, paths);
        }

        private void FinishDragOut(HookDropSource source, uint? effect, List<string> paths = null)
        {
            _mouse.PassLeftUp = false;
            _dragOutActive = false;
            if (_mouse.LeftDragging) InjectLeft(down: false); // not released (Esc, or back over the canvas): Windows' idea of it goes back up
            if (source != null && source.CameBack && _mouse.LeftDragging) { Log.Info("Drag out: back over the canvas"); return; } // a canvas drag again
            Log.Info(source?.Escaped == true ? "Drag out cancelled (Esc)" : $"Drag out ended: {Describe(effect)}");
            if (source?.Escaped == true) _mouse.CancelDrag(); // the button may still be down: its release is nobody's now
            if (effect == DragOut.DROPEFFECT_MOVE && paths != null) CurrentVirtual?.ExpectDeletion(paths); // moved away from a virtual desktop's references
            while (_mouse.Events.TryDequeue(out _)) { } // the moves and release Windows' drag-and-drop already handled
            _interaction.Cancel(); // ends the drag with the icons where they started
            Invalidate();
        }

        private static string Describe(uint? effect) =>
            effect == null ? "it couldn't start" : effect == DragOut.DROPEFFECT_NONE ? "nothing took it"
            : (effect & DragOut.DROPEFFECT_MOVE) != 0 ? "moved" : (effect & DragOut.DROPEFFECT_COPY) != 0 ? "copied" : "linked";

        /// <summary>A marked left-button press or release (the hook lets it through): Windows' own idea of the button.</summary>
        private static void InjectLeft(bool down)
        {
            // SendInput speaks of the physical buttons: with swapped buttons (left-handed), the main one is the right one.
            bool swapped = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0;
            uint flag = swapped ? (down ? 0x0008u : 0x0010u) : (down ? 0x0002u : 0x0004u);
            var input = new INPUT { type = 0 /* INPUT_MOUSE */, mi = new MOUSEINPUT { dwFlags = flag, dwExtraInfo = DesktopMouseHook.DragOutPressMarker } };
            if (SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) != 1) Log.Info("Drag out: injecting the button state failed");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public MOUSEINPUT mi; }
        [DllImport("user32", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    }
}
