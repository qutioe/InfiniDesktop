using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Phase 20 (#11, docs/phase20-drag-portals-decisions.md): canvas icons dragged out to another program, as from
    /// Explorer: a Windows drag-and-drop of a plain file list (CF_HDROP), which every program that takes files from Explorer
    /// takes. Explorer folders move or copy them (Shift / Ctrl as usual), mail programs attach them, editors open them.
    /// Started from inside a press Windows knows about (see AppController.DragOut and <see cref="PressCatcher"/>).
    /// </summary>
    /// <remarks>
    /// The shell's own data object (SHCreateDataObject of the items) was tried first: Explorer offered to take it but then
    /// took nothing. The plain list works everywhere tested.
    /// </remarks>
    internal static class DragOut
    {
        public const uint DROPEFFECT_NONE = 0, DROPEFFECT_COPY = 1, DROPEFFECT_MOVE = 2, DROPEFFECT_LINK = 4;
        public const int DRAGDROP_S_DROP = 0x40100, DRAGDROP_S_CANCEL = 0x40101, DRAGDROP_S_USEDEFAULTCURSORS = 0x40102;

        /// <summary>
        /// Runs the drag-and-drop (modal, on the UI thread) until it's dropped or cancelled. Returns the effect the target
        /// chose (NONE if nothing took it), or null if it couldn't start.
        /// </summary>
        public static uint? Run(IntPtr owner, IReadOnlyList<string> paths, IDropSource source)
        {
            OleInitialize(IntPtr.Zero); // the UI thread is STA; this only counts once more if OLE is already up
            var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new List<string>(paths).ToArray());
            int hr = DoDragDrop(data, source, DROPEFFECT_COPY | DROPEFFECT_MOVE | DROPEFFECT_LINK, out uint effect);
            if (hr < 0) { Log.Info($"Drag out failed (0x{hr:X8})"); return null; }
            return hr == DRAGDROP_S_DROP ? effect : DROPEFFECT_NONE;
        }

        [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IDropSource
        {
            [PreserveSig] int QueryContinueDrag(int escapePressed, uint keyState);
            [PreserveSig] int GiveFeedback(uint effect);
        }

        [DllImport("ole32")] private static extern int DoDragDrop(ComIDataObject data, IDropSource source, uint okEffects, out uint effect);
        [DllImport("ole32")] private static extern int OleInitialize(IntPtr reserved);
    }

    /// <summary>
    /// The drop source for <see cref="DragOut"/>: drops when the hook says the button came up, cancels on Esc, and cancels
    /// (to go on as a canvas drag) when the pointer is back over the canvas with the button still down.
    /// </summary>
    internal sealed class HookDropSource : DragOut.IDropSource
    {
        private readonly Func<bool> _buttonDown, _overCanvas;
        public bool Escaped { get; private set; }
        public bool CameBack { get; private set; }

        public HookDropSource(Func<bool> buttonDown, Func<bool> overCanvas) { _buttonDown = buttonDown; _overCanvas = overCanvas; GetAsyncKeyState(0x1B); /* forgets an Esc pressed before the drag */ }

        public int QueryContinueDrag(int escapePressed, uint keyState)
        {
            // Esc: Windows reports it only when this program has the keyboard, which it often hasn't (the drag began over another).
            if (escapePressed != 0 || (GetAsyncKeyState(0x1B) & 0x8001) != 0) { Escaped = true; return DragOut.DRAGDROP_S_CANCEL; } // down now, or pressed since the last look
            if (!_buttonDown()) return DragOut.DRAGDROP_S_DROP;
            if (_overCanvas()) { CameBack = true; return DragOut.DRAGDROP_S_CANCEL; }
            return 0; // S_OK: go on
        }

        public int GiveFeedback(uint effect) => DragOut.DRAGDROP_S_USEDEFAULTCURSORS;

        [DllImport("user32")] private static extern short GetAsyncKeyState(int vk);
    }
}
