using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace VncViewer
{
    /// <summary>
    /// Windows keys → X11 keysyms, which VNC sends. Typed characters come as characters (the keyboard layout already
    /// applied); special keys, modifiers, and letters typed with Ctrl or Alt come as keys.
    /// </summary>
    internal static class Keysyms
    {
        private static readonly Dictionary<int, uint> Special = new Dictionary<int, uint>
        {
            [0x08] = 0xFF08, [0x09] = 0xFF09, [0x0D] = 0xFF0D, [0x1B] = 0xFF1B, [0x2E] = 0xFFFF, [0x2D] = 0xFF63,
            [0x24] = 0xFF50, [0x23] = 0xFF57, [0x21] = 0xFF55, [0x22] = 0xFF56,
            [0x25] = 0xFF51, [0x26] = 0xFF52, [0x27] = 0xFF53, [0x28] = 0xFF54,
            [0x10] = 0xFFE1, [0xA0] = 0xFFE1, [0xA1] = 0xFFE2,
            [0x11] = 0xFFE3, [0xA2] = 0xFFE3, [0xA3] = 0xFFE4,
            [0x12] = 0xFFE9, [0xA4] = 0xFFE9, [0xA5] = 0xFFEA,
            [0x5B] = 0xFFEB, [0x5C] = 0xFFEC, [0x5D] = 0xFF67,
            [0x14] = 0xFFE5, [0x90] = 0xFF7F, [0x91] = 0xFF14, [0x2C] = 0xFF61, [0x13] = 0xFF13,
            [0x6A] = 0xFFAA, [0x6B] = 0xFFAB, [0x6D] = 0xFFAD, [0x6E] = 0xFFAE, [0x6F] = 0xFFAF,
        };

        /// <summary>The keysym of a special key (arrows, F-keys, modifiers, Enter…), or 0 for keys that type characters.</summary>
        public static uint ForKey(int vk)
        {
            if (Special.TryGetValue(vk, out uint k)) return k;
            if (vk >= 0x70 && vk <= 0x87) return 0xFFBE + (uint)(vk - 0x70); // F1–F24
            if (vk >= 0x60 && vk <= 0x69) return 0xFFB0 + (uint)(vk - 0x60); // numpad digits
            return 0;
        }

        /// <summary>A character key with Ctrl or Alt held (Ctrl+C…): the unshifted character's keysym, or 0.</summary>
        public static uint ForShortcut(int vk)
        {
            if (vk >= 0x41 && vk <= 0x5A) return (uint)(vk + 0x20); // a–z
            if (vk >= 0x30 && vk <= 0x39) return (uint)vk;          // 0–9
            if (vk == 0x20) return 0x20;
            uint c = MapVirtualKey((uint)vk, 2 /* MAPVK_VK_TO_CHAR */) & 0x7FFFFFFF;
            return c >= 0x20 && c < 0x7F ? char.ToLowerInvariant((char)c) : 0u;
        }

        /// <summary>A typed character's keysym (Latin-1 as itself, anything else as Unicode).</summary>
        public static uint ForChar(char c) => c >= 0x20 && c <= 0x7E || c >= 0xA0 && c <= 0xFF ? c : 0x01000000u | c;

        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    }
}
