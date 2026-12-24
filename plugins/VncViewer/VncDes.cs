using System;
using System.Text;

namespace VncViewer
{
    /// <summary>
    /// The VNC password check (RFB "VNC Authentication"): the server's 16-byte challenge encrypted with DES, keyed by the
    /// password (8 bytes at most, each byte's bits reversed). Plain DES written out here because .NET's refuses the
    /// "weak" keys some short passwords give.
    /// </summary>
    internal static class VncDes
    {
        /// <summary>The 16-byte answer to <paramref name="challenge"/> for <paramref name="password"/>.</summary>
        public static byte[] Response(byte[] challenge, string password)
        {
            if (challenge == null || challenge.Length != 16) throw new ArgumentException("A VNC challenge is 16 bytes");
            var key = new byte[8];
            var pw = Encoding.ASCII.GetBytes(password ?? "");
            for (int i = 0; i < 8 && i < pw.Length; i++) key[i] = Reverse(pw[i]);
            ulong k = ToUInt64(key, 0);
            var result = new byte[16];
            FromUInt64(Encrypt(ToUInt64(challenge, 0), k), result, 0);
            FromUInt64(Encrypt(ToUInt64(challenge, 8), k), result, 8);
            return result;
        }

        private static byte Reverse(byte b)
        {
            int r = 0;
            for (int i = 0; i < 8; i++) if ((b & (1 << i)) != 0) r |= 0x80 >> i;
            return (byte)r;
        }

        /// <summary>One DES block (big-endian bit order, as in FIPS 46).</summary>
        public static ulong Encrypt(ulong block, ulong key)
        {
            var subkeys = Subkeys(key);
            ulong ip = Permute(block, IP, 64);
            uint l = (uint)(ip >> 32), r = (uint)ip;
            for (int round = 0; round < 16; round++)
            {
                uint next = l ^ F(r, subkeys[round]);
                l = r;
                r = next;
            }
            ulong preOutput = ((ulong)r << 32) | l; // the halves swap after the last round
            return Permute(preOutput, FP, 64);
        }

        private static ulong[] Subkeys(ulong key)
        {
            ulong cd = Permute(key, PC1, 64); // 56 bits
            uint c = (uint)(cd >> 28) & 0x0FFFFFFF, d = (uint)cd & 0x0FFFFFFF;
            var keys = new ulong[16];
            for (int i = 0; i < 16; i++)
            {
                c = ((c << Shifts[i]) | (c >> (28 - Shifts[i]))) & 0x0FFFFFFF;
                d = ((d << Shifts[i]) | (d >> (28 - Shifts[i]))) & 0x0FFFFFFF;
                keys[i] = Permute(((ulong)c << 28) | d, PC2, 56); // 48 bits
            }
            return keys;
        }

        private static uint F(uint r, ulong subkey)
        {
            ulong e = Permute(r, E, 32) ^ subkey; // 48 bits
            uint s = 0;
            for (int i = 0; i < 8; i++)
            {
                int six = (int)(e >> (42 - 6 * i)) & 0x3F;
                int row = ((six & 0x20) >> 4) | (six & 1), col = (six >> 1) & 0xF;
                s = (s << 4) | S[i][row * 16 + col];
            }
            return (uint)Permute(s, P, 32);
        }

        /// <summary>Output bit i (MSB first) = input bit table[i] (1-based, MSB first, of <paramref name="inBits"/>).</summary>
        private static ulong Permute(ulong input, int[] table, int inBits)
        {
            ulong output = 0;
            foreach (int t in table) output = (output << 1) | ((input >> (inBits - t)) & 1);
            return output;
        }

        private static ulong ToUInt64(byte[] b, int at)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[at + i];
            return v;
        }

        private static void FromUInt64(ulong v, byte[] b, int at)
        {
            for (int i = 7; i >= 0; i--) { b[at + i] = (byte)v; v >>= 8; }
        }

        private static readonly int[] IP = { 58, 50, 42, 34, 26, 18, 10, 2, 60, 52, 44, 36, 28, 20, 12, 4, 62, 54, 46, 38, 30, 22, 14, 6, 64, 56, 48, 40, 32, 24, 16, 8, 57, 49, 41, 33, 25, 17, 9, 1, 59, 51, 43, 35, 27, 19, 11, 3, 61, 53, 45, 37, 29, 21, 13, 5, 63, 55, 47, 39, 31, 23, 15, 7 };
        private static readonly int[] FP = { 40, 8, 48, 16, 56, 24, 64, 32, 39, 7, 47, 15, 55, 23, 63, 31, 38, 6, 46, 14, 54, 22, 62, 30, 37, 5, 45, 13, 53, 21, 61, 29, 36, 4, 44, 12, 52, 20, 60, 28, 35, 3, 43, 11, 51, 19, 59, 27, 34, 2, 42, 10, 50, 18, 58, 26, 33, 1, 41, 9, 49, 17, 57, 25 };
        private static readonly int[] E = { 32, 1, 2, 3, 4, 5, 4, 5, 6, 7, 8, 9, 8, 9, 10, 11, 12, 13, 12, 13, 14, 15, 16, 17, 16, 17, 18, 19, 20, 21, 20, 21, 22, 23, 24, 25, 24, 25, 26, 27, 28, 29, 28, 29, 30, 31, 32, 1 };
        private static readonly int[] P = { 16, 7, 20, 21, 29, 12, 28, 17, 1, 15, 23, 26, 5, 18, 31, 10, 2, 8, 24, 14, 32, 27, 3, 9, 19, 13, 30, 6, 22, 11, 4, 25 };
        private static readonly int[] PC1 = { 57, 49, 41, 33, 25, 17, 9, 1, 58, 50, 42, 34, 26, 18, 10, 2, 59, 51, 43, 35, 27, 19, 11, 3, 60, 52, 44, 36, 63, 55, 47, 39, 31, 23, 15, 7, 62, 54, 46, 38, 30, 22, 14, 6, 61, 53, 45, 37, 29, 21, 13, 5, 28, 20, 12, 4 };
        private static readonly int[] PC2 = { 14, 17, 11, 24, 1, 5, 3, 28, 15, 6, 21, 10, 23, 19, 12, 4, 26, 8, 16, 7, 27, 20, 13, 2, 41, 52, 31, 37, 47, 55, 30, 40, 51, 45, 33, 48, 44, 49, 39, 56, 34, 53, 46, 42, 50, 36, 29, 32 };
        private static readonly int[] Shifts = { 1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1 };
        private static readonly byte[][] S =
        {
            new byte[] { 14, 4, 13, 1, 2, 15, 11, 8, 3, 10, 6, 12, 5, 9, 0, 7, 0, 15, 7, 4, 14, 2, 13, 1, 10, 6, 12, 11, 9, 5, 3, 8, 4, 1, 14, 8, 13, 6, 2, 11, 15, 12, 9, 7, 3, 10, 5, 0, 15, 12, 8, 2, 4, 9, 1, 7, 5, 11, 3, 14, 10, 0, 6, 13 },
            new byte[] { 15, 1, 8, 14, 6, 11, 3, 4, 9, 7, 2, 13, 12, 0, 5, 10, 3, 13, 4, 7, 15, 2, 8, 14, 12, 0, 1, 10, 6, 9, 11, 5, 0, 14, 7, 11, 10, 4, 13, 1, 5, 8, 12, 6, 9, 3, 2, 15, 13, 8, 10, 1, 3, 15, 4, 2, 11, 6, 7, 12, 0, 5, 14, 9 },
            new byte[] { 10, 0, 9, 14, 6, 3, 15, 5, 1, 13, 12, 7, 11, 4, 2, 8, 13, 7, 0, 9, 3, 4, 6, 10, 2, 8, 5, 14, 12, 11, 15, 1, 13, 6, 4, 9, 8, 15, 3, 0, 11, 1, 2, 12, 5, 10, 14, 7, 1, 10, 13, 0, 6, 9, 8, 7, 4, 15, 14, 3, 11, 5, 2, 12 },
            new byte[] { 7, 13, 14, 3, 0, 6, 9, 10, 1, 2, 8, 5, 11, 12, 4, 15, 13, 8, 11, 5, 6, 15, 0, 3, 4, 7, 2, 12, 1, 10, 14, 9, 10, 6, 9, 0, 12, 11, 7, 13, 15, 1, 3, 14, 5, 2, 8, 4, 3, 15, 0, 6, 10, 1, 13, 8, 9, 4, 5, 11, 12, 7, 2, 14 },
            new byte[] { 2, 12, 4, 1, 7, 10, 11, 6, 8, 5, 3, 15, 13, 0, 14, 9, 14, 11, 2, 12, 4, 7, 13, 1, 5, 0, 15, 10, 3, 9, 8, 6, 4, 2, 1, 11, 10, 13, 7, 8, 15, 9, 12, 5, 6, 3, 0, 14, 11, 8, 12, 7, 1, 14, 2, 13, 6, 15, 0, 9, 10, 4, 5, 3 },
            new byte[] { 12, 1, 10, 15, 9, 2, 6, 8, 0, 13, 3, 4, 14, 7, 5, 11, 10, 15, 4, 2, 7, 12, 9, 5, 6, 1, 13, 14, 0, 11, 3, 8, 9, 14, 15, 5, 2, 8, 12, 3, 7, 0, 4, 10, 1, 13, 11, 6, 4, 3, 2, 12, 9, 5, 15, 10, 11, 14, 1, 7, 6, 0, 8, 13 },
            new byte[] { 4, 11, 2, 14, 15, 0, 8, 13, 3, 12, 9, 7, 5, 10, 6, 1, 13, 0, 11, 7, 4, 9, 1, 10, 14, 3, 5, 12, 2, 15, 8, 6, 1, 4, 11, 13, 12, 3, 7, 14, 10, 15, 6, 8, 0, 5, 9, 2, 6, 11, 13, 8, 1, 4, 10, 7, 9, 5, 0, 15, 14, 2, 3, 12 },
            new byte[] { 13, 2, 8, 4, 6, 15, 11, 1, 10, 9, 3, 14, 5, 0, 12, 7, 1, 15, 13, 8, 10, 3, 7, 4, 12, 5, 6, 11, 0, 14, 9, 2, 7, 11, 4, 1, 9, 12, 14, 2, 0, 6, 10, 13, 15, 3, 5, 8, 2, 1, 14, 7, 4, 10, 8, 13, 15, 12, 9, 0, 3, 5, 6, 11 },
        };
    }
}
