using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using InfiniDesktop.Plugins;
using InfiniDesktop.PluginSdk;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 12: remote plugins through InfiniDesktop Agent (a fake agent here, on this computer).</summary>
    [Collection("network ports")] // Phase 43: FreePort() hands out a port another class may take first; one at a time
    public class RemotePluginTests
    {
        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static RemoteHub Hub(int port, params string[] allowed)
        {
            var hub = new RemoteHub(Dispatcher.CurrentDispatcher)
            {
                Allowed = () => allowed.Select(a => new AllowedComputer { Address = a, Name = "PC" }).ToList(),
            };
            Assert.True(hub.Start(port, loopbackOnly: true));
            return hub;
        }

        /// <summary>A fake agent: connects, says hello with one plugin, and returns its control stream.</summary>
        private static NetworkStream ConnectAgent(int port, RemotePluginInfo plugin = null)
        {
            var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            var s = client.GetStream();
            s.Write(AgentProtocol.AgentMagic, 0, 4);
            AgentProtocol.Write(s, new AgentMessage { Type = AgentProtocol.Hello, Version = AgentProtocol.Version, Computer = "TESTPC" });
            AgentProtocol.Write(s, new AgentMessage
            {
                Type = AgentProtocol.Plugins,
                Plugins = new List<RemotePluginInfo> { plugin ?? new RemotePluginInfo { Id = "test.clock", Name = "Clock", DefaultWidth = 200, DefaultHeight = 120 } },
            });
            return s;
        }

        private static void WaitFor(Func<bool> condition, int ms = 5000)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (!condition()) { Assert.True(DateTime.UtcNow < until, "timed out"); Thread.Sleep(20); }
        }

        [Fact]
        public void A_remote_plugin_keeps_its_window_options()
        {
            int port = FreePort();
            using (var hub = Hub(port, "127.0.0.1"))
            {
                var control = ConnectAgent(port, new RemotePluginInfo { Id = "test.term", Name = "Terminal", DefaultWidth = 400, DefaultHeight = 300, TitleBar = true, RightClick = true, AllKeys = true });
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                var manifest = hub.Manifests.Single();
                Assert.True(manifest.TitleBar);
                Assert.True(manifest.RightClick);
                Assert.True(manifest.AllKeys);
                GC.KeepAlive(control); // a collected stream closes the socket, and the agent goes offline
            }
        }

        [Fact]
        public void An_allowed_agent_offers_its_plugins_and_starts_one_on_request()
        {
            int port = FreePort();
            using (var hub = Hub(port, "127.0.0.1"))
            {
                var control = ConnectAgent(port);
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                var manifest = hub.Manifests.Single();
                Assert.Equal("remote:127.0.0.1:test.clock", manifest.Id);
                Assert.Equal("Clock (on TESTPC)", manifest.Name);
                Assert.Null(manifest.FileTypes); // opens no files here

                // The agent's side: answer the start request with a plugin connection carrying the token.
                var agentSide = Task.Run(() =>
                {
                    var start = AgentProtocol.Read(control);
                    while (start.Type == AgentProtocol.Ping || start.Type == AgentProtocol.Hello) start = AgentProtocol.Read(control);
                    Assert.Equal(AgentProtocol.Start, start.Type);
                    Assert.Equal("test.clock", start.PluginId);
                    var data = AgentProtocol.ConnectPlugin("127.0.0.1", port, start.Token);
                    var t = new StreamTransport(data);
                    t.Send(new PluginMessage { Type = Protocol.Hello, Version = Protocol.Version, Name = "Clock" });
                    return t.Receive();
                });
                var transport = hub.Connect(manifest.Remote, () => true);
                Assert.Equal(Protocol.Hello, transport.Receive().Type);
                transport.Send(new PluginMessage { Type = Protocol.Attach, Instance = "x", Width = 200, Height = 120 });
                Assert.True(agentSide.Wait(5000));
                Assert.Equal(Protocol.Attach, agentSide.Result.Type);

                // The agent goes away: offline, but its plugin stays known (instances keep their manifest).
                control.Dispose();
                WaitFor(() => !hub.IsOnline("127.0.0.1"));
                Assert.Single(hub.Manifests);
                Assert.Throws<IOException>(() => hub.Connect(manifest.Remote, () => true));
            }
        }

        [Fact]
        public void A_computer_that_isnt_allowed_is_refused_once_declined()
        {
            int port = FreePort();
            using (var hub = Hub(port /* nobody allowed */))
            {
                int asked = 0;
                hub.AskAllow = (a, n) => { asked++; return false; };
                // Asking runs on the UI thread: pump this test's dispatcher while the agent connects.
                var frame = new DispatcherFrame();
                var agent = Task.Run(() =>
                {
                    try { return IsClosedByHub(() => ConnectAgent(port)); } // the hub closes the connection
                    finally { frame.Continue = false; }
                });
                Dispatcher.PushFrame(frame);
                Assert.True(agent.Result);
                Assert.Equal(1, asked);
                Assert.False(hub.IsOnline("127.0.0.1"));

                // It tries again: refused for the rest of this run (closed before its hello is read), without asking again.
                Assert.True(IsClosedByHub(() => ConnectAgent(port)));
                Assert.Equal(1, asked);
            }
        }

        [Fact]
        public void A_plugin_connection_needs_the_right_token()
        {
            int port = FreePort();
            using (var hub = Hub(port, "127.0.0.1"))
            {
                Assert.True(IsClosedByHub(() => AgentProtocol.ConnectPlugin("127.0.0.1", port, "not-a-token"))); // closed straight away
            }
        }

        /// <summary>True if the hub closes the connection (the read sees the end, or the socket is reset while writing).</summary>
        private static bool IsClosedByHub(Func<NetworkStream> open)
        {
            try
            {
                var s = open();
                s.ReadTimeout = 5000;
                return s.Read(new byte[1], 0, 1) == 0;
            }
            catch (IOException) { return true; }
        }

        [Fact]
        public void A_hello_too_big_for_an_unknown_computer_is_refused_unread()
        {
            int port = FreePort();
            using (var hub = Hub(port /* nobody allowed */))
            {
                Assert.True(IsClosedByHub(() =>
                {
                    var client = new TcpClient();
                    client.Connect(IPAddress.Loopback, port);
                    var s = client.GetStream();
                    s.Write(AgentProtocol.AgentMagic, 0, 4);
                    s.Write(BitConverter.GetBytes(1024 * 1024), 0, 4); // claims a 1 MB hello
                    return s;
                }));
            }
        }

        [Fact]
        public void Removing_a_computer_closes_its_plugins_connections()
        {
            int port = FreePort();
            using (var hub = Hub(port, "127.0.0.1"))
            {
                var control = ConnectAgent(port);
                WaitFor(() => hub.IsOnline("127.0.0.1"));
                var origin = hub.Manifests.Single().Remote;
                var agentSide = Task.Run(() =>
                {
                    var start = AgentProtocol.Read(control);
                    while (start.Type != AgentProtocol.Start) start = AgentProtocol.Read(control);
                    return AgentProtocol.ConnectPlugin("127.0.0.1", port, start.Token);
                });
                var transport = hub.Connect(origin, () => true);
                var pluginEnd = agentSide.Result;
                hub.Forget("127.0.0.1");
                Assert.False(hub.IsOnline("127.0.0.1"));
                pluginEnd.ReadTimeout = 5000;
                Assert.True(IsClosedByHub(() => pluginEnd)); // the agent sees its plugin's connection end
            }
        }

        [Fact]
        public void Remote_ids_carry_the_address()
        {
            Assert.Equal("26.1.2.3", RemoteHub.AddressOf(RemoteHub.ManifestId("26.1.2.3", "infinidesktop.clock")));
            Assert.Null(RemoteHub.AddressOf("infinidesktop.clock"));
        }
    }
}
