using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// Moves/copies files exactly the way Explorer does, via SHFileOperation: the shell's progress dialog, its "replace or
    /// skip" conflict prompts, and an undo record (FOF_ALLOWUNDO), so Explorer's Ctrl+Z can undo the move.
    /// Runs on its own STA thread so a long operation never freezes the canvas. The dialogs are unowned, and the thread keeps
    /// the process alive until the operation completes, so exiting the app can't cut a move short.
    /// </summary>
    internal static class ShellFileOperations
    {
        private const uint FO_MOVE = 0x1, FO_COPY = 0x2, FO_DELETE = 0x3;
        private const ushort FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMATION = 0x10, FOF_WANTNUKEWARNING = 0x4000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom; // double-null-terminated list
            public string pTo;   // double-null-terminated
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        /// <summary>
        /// Deletes files, wherever each one is: to the Recycle Bin, or <paramref name="permanently"/>. Windows asks as it's
        /// set to (always before a permanent one, or if a file can't go to the Recycle Bin). Returns immediately.
        /// </summary>
        public static Thread DeleteAsync(IReadOnlyList<string> paths, bool permanently)
        {
            var t = new Thread(() =>
            {
                int rc = Delete(paths, permanently ? (ushort)0 : (ushort)(FOF_ALLOWUNDO | FOF_WANTNUKEWARNING), out bool aborted);
                Log.Info($"Delete of {paths.Count} item(s){(permanently ? " (permanent)" : "")}: rc=0x{rc:X} aborted={aborted}");
            })
            { IsBackground = false, Name = "Shell file operation" }; // foreground: as below
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            return t;
        }

        /// <summary>To the Recycle Bin without Windows' question (the caller asked). STA thread. True if it's done.</summary>
        public static bool Recycle(IReadOnlyList<string> paths) =>
            paths.Count == 0 || Delete(paths, FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING, out bool aborted) == 0 && !aborted;

        private static int Delete(IReadOnlyList<string> paths, ushort flags, out bool aborted)
        {
            var op = new SHFILEOPSTRUCT { wFunc = FO_DELETE, pFrom = string.Join("\0", paths) + "\0", fFlags = flags };
            int rc = SHFileOperation(ref op);
            aborted = op.fAnyOperationsAborted;
            return rc;
        }

        /// <summary>Starts the move/copy and returns immediately. <paramref name="done"/> runs on the worker thread.</summary>
        public static void MoveOrCopyAsync(IReadOnlyList<string> sources, string destinationFolder, bool copy, Action<bool> done = null)
        {
            var from = string.Join("\0", sources) + "\0"; // the marshaler adds the final terminator
            var to = destinationFolder + "\0";
            var t = new Thread(() =>
            {
                var op = new SHFILEOPSTRUCT
                {
                    hwnd = IntPtr.Zero, // unowned: the progress/conflict dialogs must outlive our windows at shutdown
                    wFunc = copy ? FO_COPY : FO_MOVE,
                    pFrom = from,
                    pTo = to,
                    fFlags = FOF_ALLOWUNDO,
                };
                int rc = SHFileOperation(ref op);
                bool ok = rc == 0 && !op.fAnyOperationsAborted;
                Log.Info($"{(copy ? "Copy" : "Move")} of {sources.Count} item(s) to '{destinationFolder}': rc=0x{rc:X} aborted={op.fAnyOperationsAborted}");
                done?.Invoke(ok);
            })
            // Foreground thread on purpose: if the app exits mid-move, the process stays alive until the shell finishes, rather
            // than killing SHFileOperation halfway (partial copies, a folder split between source and destination).
            { IsBackground = false, Name = "Shell file operation" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
    }
}
