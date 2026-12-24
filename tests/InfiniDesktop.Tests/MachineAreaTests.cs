using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Plugins;
using InfiniDesktop.PluginSdk;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 16: machine areas (#50), copying files both ways (#52), remote wells, and the agent protocol for them.</summary>
    [Collection("network ports")] // Phase 43: see RemotePluginTests
    public class MachineAreaTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "InfiniMachineTests_" + Guid.NewGuid().ToString("N").Substring(0, 8));

        public MachineAreaTests() { Directory.CreateDirectory(_root); }

        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

        private string Dir(string name) { var d = Path.Combine(_root, name); Directory.CreateDirectory(d); return d; }

        // ───────────────────────── File transfer format ─────────────────────────

        /// <summary>Two ends of a loopback TCP connection.</summary>
        private static (NetworkStream a, NetworkStream b, Action close) Pipe()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var c = new TcpClient();
            c.Connect(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
            var s = l.AcceptTcpClient();
            l.Stop();
            return (c.GetStream(), s.GetStream(), () => { c.Close(); s.Close(); });
        }

        [Fact]
        public void Files_and_folders_copy_whole_and_a_taken_name_gets_a_number()
        {
            string src = Dir("src"), dst = Dir("dst");
            File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
            var folder = Directory.CreateDirectory(Path.Combine(src, "Project"));
            File.WriteAllBytes(Path.Combine(folder.FullName, "big.bin"), Enumerable.Range(0, 300000).Select(i => (byte)i).ToArray());
            Directory.CreateDirectory(Path.Combine(folder.FullName, "empty"));
            File.WriteAllText(Path.Combine(folder.FullName, "sub.txt"), "inside");
            File.WriteAllText(Path.Combine(dst, "a.txt"), "already here");

            var (a, b, close) = Pipe();
            try
            {
                var receiving = Task.Run(() => FileTransfer.Receive(b, dst, null, null));
                long lastDone = -1;
                var reply = FileTransfer.Send(a, new[] { Path.Combine(src, "a.txt"), folder.FullName }, (d, t) => lastDone = d, CancellationToken.None);
                Assert.True(reply.Ok, reply.Reason);
                Assert.Equal(new[] { "a (2).txt", "Project" }, reply.Saved);
                Assert.Equal(new[] { "a (2).txt", "Project" }, receiving.Result);
                Assert.Equal(300000 + 5 + 6, lastDone);
            }
            finally { close(); }
            Assert.Equal("already here", File.ReadAllText(Path.Combine(dst, "a.txt")));
            Assert.Equal("hello", File.ReadAllText(Path.Combine(dst, "a (2).txt")));
            Assert.Equal(File.ReadAllBytes(Path.Combine(src, "Project", "big.bin")), File.ReadAllBytes(Path.Combine(dst, "Project", "big.bin")));
            Assert.Equal("inside", File.ReadAllText(Path.Combine(dst, "Project", "sub.txt")));
            Assert.True(Directory.Exists(Path.Combine(dst, "Project", "empty")));
        }

        [Fact]
        public void A_refusal_is_answered_before_anything_is_sent()
        {
            string src = Dir("src2");
            File.WriteAllText(Path.Combine(src, "x.txt"), "x");
            var (a, b, close) = Pipe();
            try
            {
                var receiving = Task.Run(() => FileTransfer.Receive(b, Path.Combine(_root, "nowhere"), "Accept files is off", null));
                var reply = FileTransfer.Send(a, new[] { Path.Combine(src, "x.txt") }, null, CancellationToken.None);
                Assert.False(reply.Ok);
                Assert.Equal("Accept files is off", reply.Reason);
                Assert.Empty(receiving.Result);
            }
            finally { close(); }
        }

        [Fact]
        public void A_receiver_that_gives_up_midway_is_heard_with_its_reason()
        {
            string src = Dir("src4");
            File.WriteAllBytes(Path.Combine(src, "huge.bin"), new byte[20 * 1024 * 1024]);
            var (a, b, close) = Pipe();
            try
            {
                // A receiver whose disk fills after the first entry: it answers why, then drops what still comes.
                var receiver = Task.Run(() =>
                {
                    FileTransfer.ReadJson<TransferHeader>(b);
                    FileTransfer.WriteJson(b, new TransferReply { Ok = true });
                    FileTransfer.ReadJson<TransferEntry>(b);
                    FileTransfer.WriteJson(b, new TransferReply { Reason = "There is not enough space on the disk." });
                    var sink = new byte[65536];
                    b.ReadTimeout = 3000;
                    try { while (b.Read(sink, 0, sink.Length) > 0) { } } catch { }
                });
                var reply = FileTransfer.Send(a, new[] { Path.Combine(src, "huge.bin") }, null, CancellationToken.None);
                Assert.False(reply.Ok);
                Assert.Equal("There is not enough space on the disk.", reply.Reason);
            }
            finally { close(); }
        }

        [Fact]
        public void A_missing_target_folder_is_refused()
        {
            Assert.Contains("isn't there", FileTransfer.CheckTarget(Path.Combine(_root, "gone"), 10));
            Assert.Null(FileTransfer.CheckTarget(_root, 10));
        }

        [Fact]
        public void A_copy_cut_short_leaves_no_half_file()
        {
            string dst = Dir("dst3");
            var (a, b, close) = Pipe();
            var receiving = Task.Run(() => FileTransfer.Receive(b, dst, null, null));
            FileTransfer.WriteJson(a, new TransferHeader { Count = 2, Bytes = 1010 });
            Assert.True(FileTransfer.ReadJson<TransferReply>(a).Ok);
            FileTransfer.WriteJson(a, new TransferEntry { Name = "done.txt", Size = 10 });
            a.Write(new byte[10], 0, 10);
            FileTransfer.WriteJson(a, new TransferEntry { Name = "half.bin", Size = 1000 });
            a.Write(new byte[100], 0, 100);
            a.Flush();
            Thread.Sleep(200);
            close(); // cancelled
            Assert.ThrowsAny<Exception>(() => receiving.GetAwaiter().GetResult());
            Assert.True(File.Exists(Path.Combine(dst, "done.txt"))); // finished before: stays
            Assert.False(File.Exists(Path.Combine(dst, "half.bin")));
        }

        [Fact]
        public void Sent_names_cant_leave_the_folder()
        {
            Assert.Throws<InvalidDataException>(() => FileTransfer.SafeParts("../evil.txt"));
            Assert.Throws<InvalidDataException>(() => FileTransfer.SafeParts("a/../../b"));
            Assert.Throws<InvalidDataException>(() => FileTransfer.SafeParts(""));
            Assert.Equal(new[] { "C_", "Windows", "x.txt" }, FileTransfer.SafeParts(@"C:\Windows\x.txt")); // a drive becomes a plain name
            Assert.Equal(new[] { "_CON.txt" }, FileTransfer.SafeParts("CON.txt"));
            Assert.Equal(new[] { "a_b" }, FileTransfer.SafeParts("a?b"));
        }

        [Fact]
        public void The_health_line_reads_plainly()
        {
            var h = new HealthInfo { Cpu = 12, Memory = 61, Disk = "C:", DiskFree = 210L << 30, Uptime = 3 * 86400 + 5000 };
            Assert.Equal("CPU 12% · RAM 61% · C: 210 GB free · up 3 d", h.Line());
            Assert.Equal("CPU 0% · RAM 100% · up 42 min", new HealthInfo { Cpu = -5, Memory = 140, Uptime = 42 * 60 }.Line());
            var sample = new HealthSampler().Sample(); // this computer's own
            Assert.InRange(sample.Memory, 1, 100);
            Assert.True(sample.Uptime > 0);
        }

        // ───────────────────────── The hub and an agent ─────────────────────────

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static RemoteHub Hub(int port)
        {
            var hub = new RemoteHub(Dispatcher.CurrentDispatcher)
            {
                Allowed = () => new List<AllowedComputer> { new AllowedComputer { Address = "127.0.0.1", Name = "WORKPC" } },
            };
            Assert.True(hub.Start(port, loopbackOnly: true));
            return hub;
        }

        /// <summary>A fake Phase 16 agent: hello with features, no plugins; then its control stream, past InfiniDesktop's hello.</summary>
        private static NetworkStream ConnectAgent(int port, bool features = true)
        {
            var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            var s = client.GetStream();
            s.Write(AgentProtocol.AgentMagic, 0, 4);
            AgentProtocol.Write(s, new AgentMessage { Type = AgentProtocol.Hello, Version = AgentProtocol.Version, Computer = "WORKPC", Features = features ? AgentProtocol.AllFeatures : null });
            AgentProtocol.Write(s, new AgentMessage { Type = AgentProtocol.Plugins, Plugins = new List<RemotePluginInfo>() });
            var hello = Next(s);
            Assert.Equal(AgentProtocol.Hello, hello.Type); // InfiniDesktop names itself back
            Assert.Equal(Environment.MachineName, hello.Computer);
            Assert.Contains(AgentProtocol.FeatureFiles, hello.Features);
            return s;
        }

        private static AgentMessage Next(NetworkStream s)
        {
            var m = AgentProtocol.Read(s);
            while (m != null && m.Type == AgentProtocol.Ping) m = AgentProtocol.Read(s);
            return m;
        }

        private static void WaitFor(Func<bool> condition, int ms = 5000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (!condition()) { Assert.True(DateTime.UtcNow < until, "timed out"); Thread.Sleep(20); }
        }

        [Fact]
        public void Health_is_asked_for_only_while_watched_and_kept_while_fresh()
        {
            int port = FreePort();
            using (var hub = Hub(port))
            {
                var control = ConnectAgent(port);
                WaitFor(() => hub.AddressOfComputer("workpc") == "127.0.0.1");
                Assert.True(hub.Has("127.0.0.1", AgentProtocol.FeatureHealth));
                Assert.Null(hub.HealthOf("127.0.0.1"));

                hub.WatchHealth("127.0.0.1", true);
                hub.WatchHealth("127.0.0.1", true); // no change: not sent again
                var watch = Next(control);
                Assert.Equal(AgentProtocol.WatchHealth, watch.Type);
                Assert.True(watch.On);
                AgentProtocol.Write(control, new AgentMessage { Type = AgentProtocol.Health, Health = new HealthInfo { Cpu = 7, Memory = 50 } });
                WaitFor(() => hub.HealthOf("127.0.0.1") != null);
                Assert.Equal(7, hub.HealthOf("127.0.0.1").Cpu);

                hub.WatchHealth("127.0.0.1", false);
                var stop = Next(control);
                Assert.Equal(AgentProtocol.WatchHealth, stop.Type);
                Assert.False(stop.On);
                Assert.Null(hub.HealthOf("127.0.0.1"));
            }
        }

        [Fact]
        public void An_older_agent_is_still_welcome_but_gets_no_file_or_health_requests()
        {
            int port = FreePort();
            using (var hub = Hub(port))
            {
                var control = ConnectAgent(port, features: false);
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                Assert.False(hub.Has("127.0.0.1", AgentProtocol.FeatureFiles));
                hub.WatchHealth("127.0.0.1", true); // ignored
                var ex = Assert.Throws<IOException>(() => hub.SendFiles("127.0.0.1", null, new[] { "x" }, null, CancellationToken.None));
                Assert.Contains("too old", ex.Message);
            }
        }

        [Fact]
        public void A_remote_wells_folder_browser_lists_through_the_agent()
        {
            int port = FreePort();
            using (var hub = Hub(port))
            {
                var control = ConnectAgent(port);
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                var agent = Task.Run(() =>
                {
                    var ask = Next(control);
                    Assert.Equal(AgentProtocol.ListFolders, ask.Type);
                    Assert.Equal(@"D:\Projects", ask.Path);
                    AgentProtocol.Write(control, new AgentMessage { Type = AgentProtocol.Folders, Token = ask.Token, Folders = new List<string> { @"D:\Projects\A", @"D:\Projects\B" } });
                    var ask2 = Next(control);
                    AgentProtocol.Write(control, new AgentMessage { Type = AgentProtocol.Folders, Token = ask2.Token, Reason = "Access is denied" });
                });
                Assert.Equal(new[] { @"D:\Projects\A", @"D:\Projects\B" }, hub.ListFolders("127.0.0.1", @"D:\Projects").Result);
                var ex = Assert.ThrowsAny<Exception>(() => hub.ListFolders("127.0.0.1", @"D:\Secret").GetAwaiter().GetResult());
                Assert.Equal("Access is denied", ex.Message);
                Assert.True(agent.Wait(5000));
            }
        }

        [Fact]
        public void Files_dropped_here_are_copied_to_the_agents_folder_and_a_refusal_says_why()
        {
            string src = Dir("out"), dst = Dir("agentside");
            File.WriteAllText(Path.Combine(src, "report.txt"), "numbers");
            int port = FreePort();
            using (var hub = Hub(port))
            {
                var control = ConnectAgent(port);
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                var agent = Task.Run(() =>
                {
                    // First request: accepted, into the folder asked for (a remote well's).
                    var send = Next(control);
                    Assert.Equal(AgentProtocol.SendFiles, send.Type);
                    Assert.Equal(dst, send.Path);
                    using (var net = AgentProtocol.ConnectFiles("127.0.0.1", port, send.Token)) FileTransfer.Receive(net, send.Path, null, null);
                    // Second: refused (Accept files is off over there).
                    var send2 = Next(control);
                    AgentProtocol.Write(control, new AgentMessage { Type = AgentProtocol.FilesRefused, Token = send2.Token, Reason = "Accept files from InfiniDesktop is off" });
                });
                var reply = hub.SendFiles("127.0.0.1", dst, new[] { Path.Combine(src, "report.txt") }, null, CancellationToken.None);
                Assert.True(reply.Ok, reply.Reason);
                Assert.Equal("numbers", File.ReadAllText(Path.Combine(dst, "report.txt")));
                var ex = Assert.Throws<IOException>(() => hub.SendFiles("127.0.0.1", null, new[] { Path.Combine(src, "report.txt") }, null, CancellationToken.None));
                Assert.Contains("is off", ex.Message);
                Assert.True(agent.Wait(5000));
            }
        }

        [Fact]
        public void Files_an_agent_sends_land_in_the_inbound_folder()
        {
            string src = Dir("theirs"), inbound = Dir("downloads");
            File.WriteAllText(Path.Combine(src, "photo.jpg"), "jpeg");
            int port = FreePort();
            using (var hub = Hub(port))
            {
                hub.InboundFolder = () => inbound;
                var control = ConnectAgent(port);
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                AgentProtocol.Write(control, new AgentMessage { Type = AgentProtocol.OfferFiles, Token = "offer1" });
                var answer = Next(control);
                Assert.Equal(AgentProtocol.AcceptFiles, answer.Type);
                Assert.Equal("offer1", answer.Token);
                using (var net = AgentProtocol.ConnectFiles("127.0.0.1", port, "offer1"))
                {
                    var reply = FileTransfer.Send(net, new[] { Path.Combine(src, "photo.jpg") }, null, CancellationToken.None);
                    Assert.True(reply.Ok, reply.Reason);
                }
                Assert.Equal("jpeg", File.ReadAllText(Path.Combine(inbound, "photo.jpg")));

                // A token that wasn't offered is closed unread.
                using (var net = AgentProtocol.ConnectFiles("127.0.0.1", port, "made-up"))
                {
                    net.ReadTimeout = 3000;
                    // Closed unread: an orderly close (null) or, with our bytes still unread over there, a reset (Phase 43: was flaky).
                    try { Assert.Null(AgentProtocol.ReadBlock(net, 100)); }
                    catch (IOException ex) when (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.ConnectionReset) { }
                }
                GC.KeepAlive(control); // collected earlier, its socket would close and the agent go offline (Phase 44: was flaky)
            }
        }

        // ───────────────────────── Machine areas and remote wells on the canvas ─────────────────────────

        [Fact]
        public void A_machine_area_is_saved_with_its_computer()
        {
            var z = new Zone { Name = "Work", X = 100, Y = 200, Width = 560, Height = 340, Computer = "WORKPC" };
            var back = ZoneRecord.From(z).ToZone();
            Assert.Equal("WORKPC", back.Computer);
            Assert.Null(ZoneRecord.From(new Zone { Name = "plain", Width = 100, Height = 100 }).Computer); // ordinary zones unchanged on disk
        }

        [Fact]
        public void Its_header_takes_drops_and_its_cancel_button_shows_only_while_copying()
        {
            var zones = new ZoneSet();
            zones.SetCanvas(5000, 5000);
            var z = zones.Create(new CanvasRect(100, 200, 560, 340));
            Assert.Null(zones.MachineHeaderAt(300, 190)); // an ordinary zone has no header
            z.Computer = "WORKPC";
            Assert.Same(z, zones.MachineHeaderAt(300, 190));
            Assert.Null(zones.MachineHeaderAt(300, 250)); // its body is just a zone
            var cancel = ZoneSet.MachineCancelRect(z);
            Assert.NotEqual(ZonePart.MachineCancel, zones.HitTest(cancel.X + 5, cancel.Y + 5).Part);
            z.Copy.Progress = 0.5;
            Assert.Equal(ZonePart.MachineCancel, zones.HitTest(cancel.X + 5, cancel.Y + 5).Part);
        }

        [Fact]
        public void A_remote_well_is_saved_with_its_computer_and_follows_whether_it_can_take_files()
        {
            var saved = WellSet.RemoteReady;
            try
            {
                bool online = false;
                WellSet.RemoteReady = c => c == "WORKPC" && online;
                var wells = new WellSet();
                var g = wells.NewGroup(0, 0, @"D:\Inbox", null, "WORKPC");
                var w = g.Wells.Single();
                Assert.True(w.IsRemote);
                Assert.True(w.Missing);
                Assert.Equal("Inbox on WORKPC", w.DisplayLabel);
                Assert.Empty(wells.FolderChecks()); // never looked for on this computer's disk
                online = true;
                Assert.True(wells.ApplyRemote());
                Assert.False(w.Missing);

                var back = WellGroupRecord.From(g).ToGroup().Wells.Single();
                Assert.Equal("WORKPC", back.Computer);
                Assert.Equal(@"D:\Inbox", back.Folder);
            }
            finally { WellSet.RemoteReady = saved; }
        }
    }
}
