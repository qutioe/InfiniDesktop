using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using VncViewer;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 15: the VNC viewer's protocol (#42), against a pretend VNC server.</summary>
    public class VncTests
    {
        [Fact]
        public void Des_matches_the_standard_test_vector()
        {
            Assert.Equal(0x85E813540F0AB405UL, VncDes.Encrypt(0x0123456789ABCDEFUL, 0x133457799BBCDFF1UL));
        }

        [Fact]
        public void The_password_answer_depends_on_the_password_and_takes_8_characters()
        {
            var challenge = Enumerable.Range(1, 16).Select(i => (byte)(i * 7)).ToArray();
            Assert.NotEqual(VncDes.Response(challenge, "secret"), VncDes.Response(challenge, "secreT"));
            Assert.Equal(VncDes.Response(challenge, "12345678"), VncDes.Response(challenge, "123456789")); // VNC uses 8 at most
            Assert.Equal(16, VncDes.Response(challenge, "").Length); // an empty password is a (weak) key too
        }

        [Fact]
        public void The_inflater_picks_up_again_when_more_data_arrives()
        {
            // ZRLE's zlib stream comes in pieces; reading must go on after a piece runs out.
            var data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 20000).Select(i => (i * 31 % 97).ToString())));
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data, 0, data.Length);
                compressed = ms.ToArray();
            }
            var feed = new RfbClient.FeedStream();
            var inflater = new DeflateStream(feed, CompressionMode.Decompress);
            var output = new MemoryStream();
            var buf = new byte[4096];
            int fed = 0, piece = compressed.Length / 7 + 1;
            while (output.Length < data.Length)
            {
                int n = inflater.Read(buf, 0, buf.Length);
                if (n > 0) { output.Write(buf, 0, n); continue; }
                Assert.True(fed < compressed.Length, "ran out of input before the end");
                int take = Math.Min(piece, compressed.Length - fed);
                feed.Append(compressed, fed, take);
                fed += take;
            }
            Assert.Equal(data, output.ToArray());
        }

        [Fact]
        public void Connects_and_draws_raw_copyrect_hextile_and_zrle_updates_and_sends_the_mouse()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            byte[] pointer = null;
            var server = new Thread(() =>
            {
                using (var c = listener.AcceptTcpClient())
                {
                    var s = c.GetStream();
                    Send(s, Encoding.ASCII.GetBytes("RFB 003.008\n"));
                    Read(s, 12);
                    Send(s, new byte[] { 1, 2 });                 // one security type: VNC password
                    Assert.Equal(2, Read(s, 1)[0]);
                    var challenge = Enumerable.Range(0, 16).Select(i => (byte)(200 - i)).ToArray();
                    Send(s, challenge);
                    bool ok = Read(s, 16).SequenceEqual(VncDes.Response(challenge, "secret"));
                    Send(s, U32(ok ? 0u : 1u));
                    if (!ok) { Send(s, U32(5)); Send(s, Encoding.ASCII.GetBytes("nope!")); return; }
                    Read(s, 1);                                   // ClientInit
                    Send(s, new byte[] { 0, 40, 0, 20 }); Send(s, new byte[16]); Send(s, U32(4)); Send(s, Encoding.ASCII.GetBytes("test"));
                    Read(s, 20); Read(s, 4 + 4 * 6); Read(s, 10); // pixel format, encodings, the first update request

                    var update = new MemoryStream();
                    update.Write(new byte[] { 0, 0, 0, 5 }, 0, 4);
                    Rect(update, 0, 0, 2, 1, 0);                  // Raw: red, green
                    update.Write(new byte[] { 0, 0, 255, 0, 0, 255, 0, 0 }, 0, 8);
                    Rect(update, 10, 0, 2, 1, 1);                 // CopyRect of those two
                    update.Write(new byte[] { 0, 0, 0, 0 }, 0, 4);
                    Rect(update, 16, 0, 16, 16, 5);               // Hextile: blue background, one white pixel at (1, 1)
                    update.Write(new byte[] { 2 | 8 | 16, 255, 0, 0, 0, 1, 255, 255, 255, 0, 0x11, 0x00 }, 0, 12);
                    // ZRLE, one zlib stream for both rects: a solid tile, then a plain run of 2.
                    var zrle = Zlib(new byte[] { 1, 1, 2, 3, 128, 9, 8, 7, 1 });
                    Rect(update, 0, 4, 4, 2, 16);
                    update.Write(U32((uint)zrle.Length), 0, 4); update.Write(zrle, 0, zrle.Length);
                    Rect(update, 4, 4, 2, 1, 16);
                    update.Write(U32(0), 0, 4);
                    Send(s, update.ToArray());
                    Read(s, 10);                                  // the next (incremental) update request
                    pointer = Read(s, 6);
                }
            }) { IsBackground = true };
            server.Start();

            using (var client = RfbClient.Connect("127.0.0.1", port, 3000))
            {
                client.Handshake(() => "secret");
                Assert.Equal((40, 20, "test"), (client.Width, client.Height, client.Name));
                int updates = 0;
                var done = new ManualResetEventSlim();
                client.Updated += (x, y, w, h) => { if (Interlocked.Increment(ref updates) == 5) done.Set(); };
                new Thread(client.Run) { IsBackground = true }.Start();
                Assert.True(done.Wait(5000), "the five updates didn't arrive");

                var px = new byte[40 * 20 * 4];
                client.Copy(0, 0, 40, 20, px);
                uint At(int x, int y) => BitConverter.ToUInt32(px, (y * 40 + x) * 4);
                Assert.Equal(0xFFFF0000u, At(0, 0));  // red (BGRA bytes 0,0,255,255)
                Assert.Equal(0xFF00FF00u, At(1, 0));  // green
                Assert.Equal(0xFFFF0000u, At(10, 0)); // copied
                Assert.Equal(0xFF00FF00u, At(11, 0));
                Assert.Equal(0xFF0000FFu, At(16, 0)); // hextile background
                Assert.Equal(0xFFFFFFFFu, At(17, 1)); // its white pixel
                Assert.Equal(0xFF030201u, At(3, 5));  // ZRLE solid tile (B 1, G 2, R 3)
                Assert.Equal(0xFF070809u, At(5, 4));  // …and the run in the next rect, from the same zlib stream

                client.SendPointer(12, 7, 1);
                Assert.True(server.Join(5000));
                Assert.Equal(new byte[] { 5, 1, 0, 12, 0, 7 }, pointer);
            }
            listener.Stop();
        }

        [Fact]
        public void A_wrong_password_says_so()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            new Thread(() =>
            {
                using (var c = listener.AcceptTcpClient())
                {
                    var s = c.GetStream();
                    Send(s, Encoding.ASCII.GetBytes("RFB 003.008\n")); Read(s, 12);
                    Send(s, new byte[] { 1, 2 }); Read(s, 1);
                    Send(s, new byte[16]); Read(s, 16);
                    Send(s, U32(1)); Send(s, U32(13)); Send(s, Encoding.ASCII.GetBytes("Authenticati"));  Send(s, new byte[] { (byte)'!' });
                }
            }) { IsBackground = true }.Start();
            using (var client = RfbClient.Connect("127.0.0.1", port, 3000))
            {
                var ex = Assert.Throws<RfbException>(() => client.Handshake(() => "guess"));
                Assert.True(ex.AuthFailed);
            }
            listener.Stop();
        }

        [Fact]
        public void Keys_become_keysyms()
        {
            Assert.Equal(0xFF0Du, Keysyms.ForKey(0x0D));  // Enter
            Assert.Equal(0xFFBEu, Keysyms.ForKey(0x70));  // F1
            Assert.Equal(0xFFE3u, Keysyms.ForKey(0x11));  // Ctrl
            Assert.Equal(0u, Keysyms.ForKey(0x41));       // A types a character
            Assert.Equal((uint)'c', Keysyms.ForShortcut(0x43)); // Ctrl+C sends c
            Assert.Equal((uint)'é', Keysyms.ForChar('é'));
            Assert.Equal(0x010020ACu, Keysyms.ForChar('€'));
        }

        private static void Rect(Stream s, int x, int y, int w, int h, int encoding)
        {
            var b = new byte[] { (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y, (byte)(w >> 8), (byte)w, (byte)(h >> 8), (byte)h };
            s.Write(b, 0, 8);
            s.Write(U32((uint)encoding), 0, 4);
        }

        private static byte[] Zlib(byte[] data)
        {
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78); ms.WriteByte(0x9C); // the zlib header the viewer skips
                using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data, 0, data.Length);
                return ms.ToArray();
            }
        }

        private static byte[] U32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        private static void Send(Stream s, byte[] b) { s.Write(b, 0, b.Length); s.Flush(); }

        private static byte[] Read(Stream s, int n)
        {
            var b = new byte[n];
            int at = 0;
            while (at < n) { int got = s.Read(b, at, n - at); if (got <= 0) throw new IOException("closed"); at += got; }
            return b;
        }
    }
}
