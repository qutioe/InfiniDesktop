using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace InfiniDesktop.PluginSdk
{
    /// <summary>
    /// A bidirectional message channel to the other side (decision B2: one abstraction, several transports).
    /// <see cref="Send"/> may be called from any thread; <see cref="Receive"/> belongs to one reader thread.
    /// </summary>
    public interface IMessageTransport : IDisposable
    {
        void Send(PluginMessage message);
        /// <summary>Blocks for the next message; null once the other side has gone.</summary>
        PluginMessage Receive();
        /// <summary>Total frame bytes received so far (for the host's per-plugin read budget).</summary>
        long BytesReceived { get; }
    }

    /// <summary>The frame format of <see cref="Protocol"/>: encode/decode, independent of the transport.</summary>
    public static class Framing
    {
        private static readonly DataContractJsonSerializer Serializer = new DataContractJsonSerializer(typeof(PluginMessage));

        public static byte[] Encode(PluginMessage message)
        {
            byte[] json;
            using (var ms = new MemoryStream())
            {
                Serializer.WriteObject(ms, message);
                json = ms.ToArray();
            }
            var payload = message.Payload ?? new byte[0];
            if (json.Length > Protocol.MaxJsonBytes || payload.Length > Protocol.MaxBinaryBytes)
                throw new InvalidDataException($"Message too large ({json.Length} + {payload.Length} bytes)");
            var frame = new byte[8 + json.Length + payload.Length];
            BitConverter.GetBytes(json.Length).CopyTo(frame, 0);
            BitConverter.GetBytes(payload.Length).CopyTo(frame, 4);
            json.CopyTo(frame, 8);
            payload.CopyTo(frame, 8 + json.Length);
            return frame;
        }

        /// <summary>Reads one frame from a stream; null at end of stream.</summary>
        public static PluginMessage Read(Stream stream) => Read(stream, out _);

        /// <summary>Reads one frame; <paramref name="frameBytes"/> is its size on the wire.</summary>
        public static PluginMessage Read(Stream stream, out int frameBytes)
        {
            frameBytes = 0;
            var header = ReadExactly(stream, 8);
            if (header == null) return null;
            int jsonLength = BitConverter.ToInt32(header, 0), binLength = BitConverter.ToInt32(header, 4);
            if (jsonLength <= 0 || jsonLength > Protocol.MaxJsonBytes || binLength < 0 || binLength > Protocol.MaxBinaryBytes)
                throw new InvalidDataException($"Bad frame header ({jsonLength}, {binLength})");
            var json = ReadExactly(stream, jsonLength);
            var bin = binLength > 0 ? ReadExactly(stream, binLength) : new byte[0];
            if (json == null || bin == null) return null;
            frameBytes = 8 + jsonLength + binLength;
            return Decode(json, bin);
        }

        /// <summary>Decodes a whole frame held in memory.</summary>
        public static PluginMessage Decode(byte[] frame, int length)
        {
            using (var ms = new MemoryStream(frame, 0, length)) return Read(ms) ?? throw new InvalidDataException("Truncated frame");
        }

        private static PluginMessage Decode(byte[] json, byte[] bin)
        {
            PluginMessage m;
            using (var ms = new MemoryStream(json)) m = (PluginMessage)Serializer.ReadObject(ms);
            if (m == null || string.IsNullOrEmpty(m.Type)) throw new InvalidDataException("Message without a type");
            m.Payload = bin.Length > 0 ? bin : null;
            return m;
        }

        private static byte[] ReadExactly(Stream stream, int count)
        {
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n <= 0) return null;
                read += n;
            }
            return buffer;
        }
    }

    /// <summary>Frames over any duplex stream (used for named pipes).</summary>
    public class StreamTransport : IMessageTransport
    {
        private readonly Stream _stream;
        private readonly object _writeLock = new object();

        public StreamTransport(Stream stream) { _stream = stream; }

        public void Send(PluginMessage message)
        {
            var frame = Framing.Encode(message);
            lock (_writeLock)
            {
                _stream.Write(frame, 0, frame.Length);
                _stream.Flush();
            }
        }

        public PluginMessage Receive()
        {
            var m = Framing.Read(_stream, out int bytes);
            BytesReceived += bytes;
            return m;
        }

        public long BytesReceived { get; private set; }

        public virtual void Dispose() => _stream.Dispose();
    }

    /// <summary>
    /// Local transport (B2): a named pipe that only the current user can open. Both ends are overlapped
    /// (<see cref="PipeOptions.Asynchronous"/>): on a synchronous handle Windows serializes reads and writes, so a pending
    /// read on the reader thread would block every send (found in the Phase 5 prototype).
    /// </summary>
    public static class PipeTransport
    {
        /// <summary>Small messages never wait for the reader; bigger ones (images) stream through as the other side reads.</summary>
        public const int BufferSize = 64 * 1024;

        /// <summary>Host side: creates the pipe. Call <see cref="WaitForPlugin"/> once the plugin process is started.</summary>
        public static NamedPipeServerStream CreateServer(string name)
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, BufferSize, BufferSize, security);
        }

        /// <summary>Waits for the plugin to connect; gives up when <paramref name="keepWaiting"/> says so (polled every 200 ms).</summary>
        public static IMessageTransport WaitForPlugin(NamedPipeServerStream server, Func<bool> keepWaiting)
        {
            var connect = server.BeginWaitForConnection(null, null);
            while (!connect.AsyncWaitHandle.WaitOne(200))
                if (!keepWaiting()) throw new TimeoutException("plugin didn't connect");
            server.EndWaitForConnection(connect);
            return new StreamTransport(server);
        }

        /// <summary>Plugin side.</summary>
        public static IMessageTransport Connect(string name, int timeoutMs = 5000)
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);
            return new StreamTransport(pipe);
        }
    }
}
