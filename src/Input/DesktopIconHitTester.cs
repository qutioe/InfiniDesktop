using System;
using System.Runtime.InteropServices;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Input
{
    /// <summary>
    /// Asks Explorer's desktop ListView (SysListView32 under SHELLDLL_DefView) whether a screen point is on a
    /// real desktop icon. LVM_HITTEST takes a pointer, so the struct must live in Explorer's address space:
    /// we keep one small buffer allocated there and reuse it. Only used from the hook thread.
    /// </summary>
    internal sealed class DesktopIconHitTester : IDisposable
    {
        private static readonly UIntPtr BufferSize = (UIntPtr)Marshal.SizeOf<LVHITTESTINFO>();
        private const uint TimeoutMs = 100; // keeps the whole claim decision under DesktopMouseHook.MaxClaimDecisionMs

        private uint _pid;
        private IntPtr _process, _remoteBuffer;

        /// <summary>True if the point is on an icon, or if we can't tell (so we fail safe and leave input to Explorer).</summary>
        public bool IsOverIcon(IntPtr listView, POINT screenPt)
        {
            GetWindowThreadProcessId(listView, out uint pid);
            if (!EnsureBuffer(pid)) return true;

            var pt = screenPt;
            ScreenToClient(listView, ref pt);
            var info = new LVHITTESTINFO { pt = pt, iItem = -1 };
            if (!WriteProcessMemory(_process, _remoteBuffer, ref info, BufferSize, out _)) return true;

            // SMTO_BLOCK: no nested hook callbacks may be dispatched on this thread while we wait (re-entrancy).
            IntPtr ok = SendMessageTimeout(listView, LVM_HITTEST, IntPtr.Zero, _remoteBuffer, SMTO_BLOCK | SMTO_ABORTIFHUNG, TimeoutMs, out IntPtr item);
            if (ok == IntPtr.Zero) return true;
            return item.ToInt64() >= 0;
        }

        /// <summary>Opens Explorer's process and allocates the buffer ahead of time, so the first press is fast. Hook thread only.</summary>
        public void Prime(IntPtr anyExplorerWindow)
        {
            if (anyExplorerWindow == IntPtr.Zero) return;
            GetWindowThreadProcessId(anyExplorerWindow, out uint pid);
            if (pid != 0) EnsureBuffer(pid);
        }

        private bool EnsureBuffer(uint pid)
        {
            if (pid == _pid && _remoteBuffer != IntPtr.Zero) return true;
            Release();
            _process = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
            if (_process == IntPtr.Zero) { Log.Info($"Hit tester: OpenProcess({pid}) failed {Marshal.GetLastWin32Error()}"); return false; }
            _remoteBuffer = VirtualAllocEx(_process, IntPtr.Zero, BufferSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (_remoteBuffer == IntPtr.Zero) { Log.Info($"Hit tester: VirtualAllocEx failed {Marshal.GetLastWin32Error()}"); Release(); return false; }
            _pid = pid;
            return true;
        }

        private void Release()
        {
            if (_remoteBuffer != IntPtr.Zero) VirtualFreeEx(_process, _remoteBuffer, UIntPtr.Zero, MEM_RELEASE);
            if (_process != IntPtr.Zero) CloseHandle(_process);
            _remoteBuffer = _process = IntPtr.Zero;
            _pid = 0;
        }

        public void Dispose() => Release();
    }
}
