# Dumps the Progman / WorkerW / SHELLDLL_DefView window structure (diagnostic only).
param([switch]$Spawn)
Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class P {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc p, IntPtr l);
  [DllImport("user32", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string w);
  [DllImport("user32")] public static extern IntPtr GetParent(IntPtr h);
  [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32")] public static extern int GetWindowLong(IntPtr h, int i);
  [DllImport("user32")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint f, uint t, out IntPtr r);
  public static string Cls(IntPtr h){var s=new StringBuilder(256);GetClassName(h,s,256);return s.ToString();}
  public static List<IntPtr> Top(){var l=new List<IntPtr>();EnumWindows((h,x)=>{l.Add(h);return true;},IntPtr.Zero);return l;}
  public static List<IntPtr> Kids(IntPtr p){var l=new List<IntPtr>();EnumChildWindows(p,(h,x)=>{l.Add(h);return true;},IntPtr.Zero);return l;}
}
"@
$progman = [P]::FindWindow("Progman", [NullString]::Value)
if ($Spawn) { $r=[IntPtr]::Zero; [void][P]::SendMessageTimeout($progman, 0x052C, [IntPtr]0xD, [IntPtr]1, 0, 1000, [ref]$r) }
"Progman = 0x{0:X}" -f $progman.ToInt64()
"-- top-level Progman/WorkerW windows (z-order):"
foreach ($h in [P]::Top()) { $c=[P]::Cls($h); if ($c -eq "Progman" -or $c -eq "WorkerW") { "  0x{0:X} {1} visible={2} exstyle=0x{3:X}" -f $h.ToInt64(),$c,[P]::IsWindowVisible($h),[P]::GetWindowLong($h,-20) } }
"-- children of Progman:"
foreach ($h in [P]::Kids($progman)) { "  0x{0:X} {1} parent=0x{2:X} visible={3}" -f $h.ToInt64(),[P]::Cls($h),[P]::GetParent($h).ToInt64(),[P]::IsWindowVisible($h) }
