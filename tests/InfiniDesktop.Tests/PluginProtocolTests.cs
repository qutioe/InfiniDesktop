using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniDesktop.PluginSdk;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class PluginProtocolTests
    {
        private static PluginMessage Sample() => new PluginMessage
        {
            Type = Protocol.Present,
            Instance = "abc",
            Ops = new List<DrawOp> { DrawOp.Rect(1, 2, 3, 4, 0xFF112233), DrawOp.Label("hé ✓", 0, 0, 100, 20, 12, 0xFFFFFFFF, bold: true, align: 1) },
            Paths = new List<string> { @"C:\a b\c.txt" },
            Payload = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray(),
        };

        private static void AssertSame(PluginMessage a, PluginMessage b)
        {
            Assert.Equal(a.Type, b.Type);
            Assert.Equal(a.Instance, b.Instance);
            Assert.Equal(a.Ops.Count, b.Ops.Count);
            Assert.Equal("hé ✓", b.Ops[1].Text);
            Assert.True(b.Ops[1].Bold);
            Assert.Equal(a.Paths, b.Paths);
            Assert.Equal(a.Payload, b.Payload);
        }

        [Fact]
        public void Frames_round_trip_with_a_binary_tail()
        {
            var frame = Framing.Encode(Sample());
            AssertSame(Sample(), Framing.Decode(frame, frame.Length));
        }

        [Fact]
        public void Messages_without_payload_have_none_after_decoding()
        {
            var frame = Framing.Encode(new PluginMessage { Type = Protocol.Log, Text = "x" });
            Assert.Null(Framing.Decode(frame, frame.Length).Payload);
        }

        [Fact]
        public void Corrupt_headers_are_rejected_not_allocated()
        {
            var bad = new byte[8];
            BitConverter.GetBytes(int.MaxValue).CopyTo(bad, 0);
            Assert.Throws<InvalidDataException>(() => Framing.Read(new MemoryStream(bad)));
            Assert.Null(Framing.Read(new MemoryStream(new byte[3]))); // truncated header = end of stream
        }

        [Fact]
        public void Named_pipe_transport_round_trips_both_ways()
        {
            string name = "InfiniDesktopTest." + Guid.NewGuid().ToString("N");
            using (var server = PipeTransport.CreateServer(name))
            {
                var clientTask = Task.Run(() => PipeTransport.Connect(name));
                using (var host = PipeTransport.WaitForPlugin(server, () => true))
                using (var plugin = clientTask.Result)
                {
                    var received = Task.Run(() => host.Receive()); // a big write waits for the reader, like in the app
                    plugin.Send(Sample());
                    AssertSame(Sample(), received.Result);
                    host.Send(new PluginMessage { Type = Protocol.Shutdown });
                    Assert.Equal(Protocol.Shutdown, plugin.Receive().Type);
                }
            }
        }

    }

    public class PluginBaseTests
    {
        private sealed class EchoPlugin : PluginBase
        {
            public override string Name => "Echo";
            protected override void OnAttach(PluginInstance instance)
            {
                var (w, _) = MeasureText("hello", 12); // waits for the host from inside a handler: must not deadlock
                instance.Present(new List<DrawOp> { DrawOp.Rect(0, 0, (float)w, (float)instance.Height, 0xFF000000) });
                instance.SaveState("state:" + instance.State);
            }
            protected override void OnPointer(PluginInstance instance, PointerArgs e) =>
                instance.Present(new List<DrawOp> { DrawOp.Label(e.Kind + "@" + e.X, 0, 0, 10, 10, 9, 0xFFFFFFFF) });
        }

        [Fact]
        public void A_plugin_attaches_measures_presents_and_saves_state()
        {
            string name = "InfiniDesktopTest." + Guid.NewGuid().ToString("N");
            using (var server = PipeTransport.CreateServer(name))
            {
                var pluginTask = Task.Run(() => new EchoPlugin().Run(new[] { "--pipe", name }));
                using (var host = PipeTransport.WaitForPlugin(server, () => true))
                {
                    var hello = host.Receive();
                    Assert.Equal(Protocol.Hello, hello.Type);
                    Assert.Equal(Protocol.Version, hello.Version);
                    Assert.Equal("Echo", hello.Name);

                    host.Send(new PluginMessage { Type = Protocol.Attach, Instance = "i1", Width = 200, Height = 100, Scale = 2, State = "old" });
                    var measure = host.Receive();
                    Assert.Equal(Protocol.MeasureText, measure.Type);
                    host.Send(new PluginMessage { Type = Protocol.Measured, RequestId = measure.RequestId, Width = 33, Height = 16 });
                    var present = host.Receive();
                    Assert.Equal(Protocol.Present, present.Type);
                    Assert.Equal(33, present.Ops[0].W);
                    var save = host.Receive();
                    Assert.Equal("state:old", save.State);

                    host.Send(new PluginMessage { Type = Protocol.Pointer, Instance = "i1", Kind = "down", X = 5 });
                    Assert.Equal("down@5", host.Receive().Ops[0].Text);
                    host.Send(new PluginMessage { Type = Protocol.Pointer, Instance = "nope", Kind = "down" }); // unknown instance: ignored

                    host.Send(new PluginMessage { Type = Protocol.Shutdown });
                    Assert.True(pluginTask.Wait(5000));
                    Assert.Equal(0, pluginTask.Result);
                }
            }
        }
    }
}
