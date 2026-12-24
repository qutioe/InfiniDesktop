using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniDesktop.Canvas;
using DocumentViewer;
using InfiniDesktop.Plugins;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Portals;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using InfiniDesktop.Surface;
using VncViewer;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>The review before 0.5.0: the canvas's drawing, windows that had to fit, updates offered, and plugins.</summary>
    [Collection("Review")]
    public class ReviewFixTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktop.Review." + Guid.NewGuid().ToString("N"));
        public ReviewFixTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        [DllImport("user32", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(int ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32")] private static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32")] private static extern bool PeekMessage(out Msg m, IntPtr h, uint min, uint max, uint remove);
        [DllImport("user32")] private static extern IntPtr DispatchMessage(ref Msg m);
        [StructLayout(LayoutKind.Sequential)] private struct Msg { public IntPtr hwnd; public uint message; public IntPtr w, l; public uint time; public int x, y; }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // without a graphics card
        public void The_canvas_goes_on_after_its_size_changed_again_and_again(bool software)
        {
            Exception failure = null;
            var t = new Thread(() =>
            {
                IntPtr window = IntPtr.Zero;
                try
                {
                    if (software) Environment.SetEnvironmentVariable("INFINI_SOFTWARE_3D", "1");
                    window = CreateWindowEx(0x08000080 /* no activation, no taskbar button */, "Static", "InfiniDesktop test", 0x90000000 /* popup, visible */, 0, 0, 200, 150, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    using (var surface = new D2DImageSurface(window))
                    {
                        if (software) Assert.False(surface.WpfPathWorks);
                        for (int size = 0; size < 6; size++)
                        {
                            surface.Resize(200 + size * 10, 150 + size * 10, 96);
                            surface.PresentIn(window);
                            for (int frame = 0; frame < 4; frame++)
                            {
                                var waited = Stopwatch.StartNew();
                                while (!surface.ReadyForFrame)
                                {
                                    while (PeekMessage(out var m, IntPtr.Zero, 0, 0, 1)) DispatchMessage(ref m);
                                    Assert.True(waited.ElapsedMilliseconds < 1500, $"no frame after size change {size}"); // (it starts over by itself after 2 s: not needed here)
                                    Thread.Sleep(2);
                                }
                                Assert.True(surface.Render(rt => rt.Clear(new Vortice.Mathematics.Color4(0, 0, 0.2f, 1))), $"size {size}, frame {frame}");
                            }
                        }
                    }
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    Environment.SetEnvironmentVariable("INFINI_SOFTWARE_3D", null);
                    if (window != IntPtr.Zero) DestroyWindow(window);
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            Assert.True(t.Join(30000));
            Assert.True(failure == null, failure?.ToString());
        }

        [Fact]
        public void What_was_made_to_fit_a_small_view_goes_back_to_its_place()
        {
            var place = new FittedPlace();
            var wanted = new CanvasRect(1500, 800, 600, 400);
            var small = new CanvasRect(200, 100, 600, 400);
            place.Fitted(place.Wanted(wanted), small);
            Assert.Equal(wanted.X, place.Wanted(small).X);          // still remembered (and saved)
            place.Fitted(place.Wanted(small), new CanvasRect(100, 50, 300, 200)); // smaller still
            Assert.Equal(600, place.Wanted(new CanvasRect(100, 50, 300, 200)).Width);
            var moved = new CanvasRect(120, 60, 300, 200);          // the user moved it: that's its place now
            Assert.Equal(120, place.Wanted(moved).X);
        }

        [Theory]
        [InlineData("0.5.0+abc", false)]    // this very build
        [InlineData("0.5.0+def", true)]     // the same version, built again (its file is newer)
        [InlineData("0.5.1+def", true)]
        [InlineData("0.4.9+def", false)]    // an old release downloaded again
        [InlineData("Phase 43+def", false)] // from before versions were numbers
        public void Only_a_newer_package_is_offered(string package, bool offered) => Assert.Equal(offered, AppController.IsUpdate(package, "0.5.0", "abc"));

        [Fact]
        public void Numbers_and_shortcuts_are_read_as_people_type_them()
        {
            Assert.True(RuleEditorWindow.Number("1.5", out double a) && RuleEditorWindow.Number(" 1,5 ", out double b) && a == 1.5 && b == 1.5);
            Assert.False(RuleEditorWindow.Number("a", out _));
            Assert.False(GlobalHotkey.TryParse("Shift+A", out _, out _)); // it would swallow capital letters everywhere
            Assert.True(GlobalHotkey.TryParse("Ctrl+Shift+A", out _, out _));
            Assert.True(GlobalHotkey.TryParse("Shift+F9", out _, out _));
        }

        [Fact]
        public void A_small_icon_in_the_corner_of_a_big_square_is_noticed()
        {
            var p = new IconPixels { Width = 256, Height = 256, Bgra = new byte[256 * 256 * 4] };
            p.Bgra[(40 * 256 + 40) * 4 + 3] = 255;
            Assert.True(ShellIconLoader.OnlyInCorner(p, 48));
            p.Bgra[(40 * 256 + 200) * 4 + 3] = 255;
            Assert.False(ShellIconLoader.OnlyInCorner(p, 48));
        }

        [Fact]
        public void Long_text_is_drawn_in_pieces_and_none_is_lost()
        {
            string line = new string('x', 40000);
            var pieces = MarkdownLayout.Pieces(line).ToList();
            Assert.Equal(line, string.Concat(pieces));
            Assert.All(pieces, p => Assert.True(p.Length <= 15000));
            string code = string.Join("\n", Enumerable.Range(0, 5000).Select(i => "line " + i));
            Assert.Equal(code, string.Join("\n", MarkdownLayout.Pieces(code))); // cut at line ends
            Assert.Equal(new[] { "" }, MarkdownLayout.Pieces(""));
        }

        [Fact]
        public void A_server_with_an_impossible_screen_is_refused()
        {
            var said = new MemoryStream();
            void Say(params byte[] b) => said.Write(b, 0, b.Length);
            var text = Encoding.ASCII.GetBytes("RFB 003.008\n");
            Say(text); Say(1, 1); Say(0, 0, 0, 0);       // one login: none; fine
            Say(0x80, 0, 0x80, 0); Say(new byte[20]);    // 32768×32768
            said.Position = 0;
            Assert.Throws<RfbException>(() => new RfbClient(new TwoWay(said)).Handshake(null));
        }

        /// <summary>Reads what the server said; what's written goes nowhere.</summary>
        private sealed class TwoWay : Stream
        {
            private readonly Stream _in;
            public TwoWay(Stream input) => _in = input;
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] b, int o, int c) => _in.Read(b, o, c);
            public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) { }
        }

        [Fact]
        public void A_locked_file_ends_a_copy_at_once_and_is_named()
        {
            string file = Path.Combine(_dir, "locked.txt");
            File.WriteAllText(file, "x");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var there = new TcpClient())
                {
                    there.Connect((IPEndPoint)listener.LocalEndpoint);
                    using (var here = listener.AcceptTcpClient())
                    {
                        var ready = Encoding.UTF8.GetBytes("{\"Ok\":true}");
                        var s = there.GetStream();
                        s.Write(BitConverter.GetBytes(ready.Length), 0, 4);
                        s.Write(ready, 0, ready.Length);
                        var sending = Task.Run(() => FileTransfer.Send(here.GetStream(), new[] { file }, null, CancellationToken.None));
                        var ex = Assert.Throws<AggregateException>(() => Assert.True(sending.Wait(5000), "still waiting"));
                        Assert.Contains("locked.txt", ex.GetBaseException().Message + ex.InnerException.Message);
                    }
                }
            }
            finally { listener.Stop(); }
        }

        [Fact]
        public void A_python_plugin_still_hears_clicks_when_its_timer_is_slow()
        {
            if (!(PythonLocator.Find() is var (python, prefix))) return;
            string repo = AppDomain.CurrentDomain.BaseDirectory;
            while (repo != null && !File.Exists(Path.Combine(repo, "InfiniDesktop.sln"))) repo = Path.GetDirectoryName(repo);
            string result = Path.Combine(_dir, "heard.txt"), script = Path.Combine(_dir, "t.py");
            File.WriteAllText(script, $@"
import sys, time, threading, os
sys.path.insert(0, r'{Path.Combine(repo, "sdk", "python")}')
import infinidesktop_plugin as sdk
base = next(c for c in vars(sdk).values() if isinstance(c, type) and hasattr(c, '_handler_loop'))
p = base()
heard = []
p.every(0.01, lambda: time.sleep(0.03))
threading.Thread(target=p._handler_loop, daemon=True).start()
time.sleep(0.3)
p.post(lambda: heard.append(1))
time.sleep(0.7)
open(r'{result}', 'w').write(str(len(heard)))
os._exit(0)
");
            using (var run = Process.Start(new ProcessStartInfo(python, $"{prefix}\"{script}\"") { UseShellExecute = false, CreateNoWindow = true }))
                Assert.True(run.WaitForExit(20000));
            Assert.Equal("1", File.ReadAllText(result));
        }
    }
}
