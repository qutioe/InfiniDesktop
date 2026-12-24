using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace InfiniDesktop.PluginSdk
{
    /// <summary>
    /// Remote plugins (Phase 12, docs/phase12-remote-plugins-decisions.md): how InfiniDesktop Agent on another computer
    /// talks to InfiniDesktop. Plain TCP on one port (default <see cref="DefaultPort"/>); the agent always connects.
    ///
    /// Each connection starts with 4 magic bytes saying what it is:
    ///   "IDAG" — the agent's control connection: then <see cref="AgentMessage"/>s both ways, each as
    ///            <c>[int32 length][UTF-8 JSON]</c>. The agent sends <see cref="Hello"/> first, then <see cref="Plugins"/>.
    ///   "IDPL" — one plugin's messages: then <c>[int32 length][UTF-8 token]</c> (from <see cref="Start"/>), then ordinary
    ///            plugin frames (docs/plugin-protocol.md) both ways, relayed by the agent from the plugin's pipe.
    ///   "IDFT" — Phase 16: one copy of files, either way: then the token block, then <see cref="FileTransfer"/>'s format.
    ///
    /// Phase 16 kept <see cref="Version"/> at 1, so older agents still connect. What a side can do beyond that is in its
    /// hello's <see cref="AgentMessage.Features"/>, and a message type a side doesn't know is ignored.
    /// </summary>
    public static class AgentProtocol
    {
        public const int Version = 1;
        public const int DefaultPort = 47800;
        public const int MaxControlBytes = 8 * 1024 * 1024;

        public static readonly byte[] AgentMagic = Encoding.ASCII.GetBytes("IDAG");
        public static readonly byte[] PluginMagic = Encoding.ASCII.GetBytes("IDPL");
        public static readonly byte[] FileMagic = Encoding.ASCII.GetBytes("IDFT");

        /// <summary>Phase 16 features, named in hello: health lines; file copies both ways and folder browsing.</summary>
        public const string FeatureHealth = "health", FeatureFiles = "files";
        public static List<string> AllFeatures => new List<string> { FeatureHealth, FeatureFiles };

        // ── Agent → InfiniDesktop ──
        public const string Hello = "hello";             // Version, Computer, Features (small: it's read before the computer is allowed)
        public const string Plugins = "plugins";         // Plugins: sent right after hello, and whenever the list changes
        public const string StartFailed = "startFailed"; // Token, Reason
        public const string Health = "health";           // Health: every 5 s while watched (Phase 16)
        public const string Folders = "folders";         // Token, Folders or Reason: the answer to ListFolders
        public const string OfferFiles = "offerFiles";   // Token: the agent wants to send files here (answered AcceptFiles or FilesRefused)
        // ── InfiniDesktop → agent ──
        public const string Start = "start";             // PluginId, Token: start it and open an "IDPL" connection with the token
        public const string WatchHealth = "watchHealth"; // On: send Health every 5 s (while a machine area shows it), or stop
        public const string ListFolders = "listFolders"; // Token, Path (null: the drives): folder names only, never files
        public const string SendFiles = "sendFiles";     // Token, Path (null: the agent's receive folder): connect "IDFT" and receive
        public const string AcceptFiles = "acceptFiles"; // Token: connect "IDFT" with it and send
        // ── Both ──
        public const string Ping = "ping";               // keeps idle connections checked (every 10 s)
        public const string FilesRefused = "filesRefused"; // Token, Reason: that copy won't happen
        // Phase 16: InfiniDesktop also sends hello, once an agent is in: its own Computer name and Features.

        private static readonly DataContractJsonSerializer Serializer = new DataContractJsonSerializer(typeof(AgentMessage));

        public static void Write(Stream stream, AgentMessage message)
        {
            byte[] json;
            using (var ms = new MemoryStream()) { Serializer.WriteObject(ms, message); json = ms.ToArray(); }
            if (json.Length > MaxControlBytes) throw new InvalidDataException("Agent message too large");
            WriteBlock(stream, json);
        }

        /// <summary>The next message, or null when the other side has gone.</summary>
        public static AgentMessage Read(Stream stream) => Read(stream, MaxControlBytes);

        /// <summary>The next message, at most <paramref name="maxBytes"/> long (a hello from a computer not yet allowed is tiny).</summary>
        public static AgentMessage Read(Stream stream, int maxBytes)
        {
            var json = ReadBlock(stream, Math.Min(maxBytes, MaxControlBytes));
            if (json == null) return null;
            using (var ms = new MemoryStream(json))
            {
                var m = (AgentMessage)Serializer.ReadObject(ms);
                if (m == null || string.IsNullOrEmpty(m.Type)) throw new InvalidDataException("Agent message without a type");
                return m;
            }
        }

        public static void WriteBlock(Stream stream, byte[] data)
        {
            var frame = new byte[4 + data.Length];
            BitConverter.GetBytes(data.Length).CopyTo(frame, 0);
            data.CopyTo(frame, 4);
            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }

        public static byte[] ReadBlock(Stream stream, int maxBytes)
        {
            var header = ReadExactly(stream, 4);
            if (header == null) return null;
            int length = BitConverter.ToInt32(header, 0);
            if (length < 0 || length > maxBytes) throw new InvalidDataException($"Bad block length {length}");
            return ReadExactly(stream, length);
        }

        public static byte[] ReadExactly(Stream stream, int count)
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

        /// <summary>Socket options for every connection: no Nagle delay (pointer moves), and TCP keep-alive.</summary>
        public static void Tune(Socket socket)
        {
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }

        /// <summary>Agent side: opens a plugin's data connection to InfiniDesktop.</summary>
        public static NetworkStream ConnectPlugin(string host, int port, string token) => ConnectWith(PluginMagic, host, port, token);

        /// <summary>Agent side: opens a file copy's connection to InfiniDesktop (Phase 16).</summary>
        public static NetworkStream ConnectFiles(string host, int port, string token) => ConnectWith(FileMagic, host, port, token);

        private static NetworkStream ConnectWith(byte[] magic, string host, int port, string token)
        {
            var client = new TcpClient();
            client.Connect(host, port);
            Tune(client.Client);
            var stream = client.GetStream();
            stream.Write(magic, 0, magic.Length);
            WriteBlock(stream, Encoding.UTF8.GetBytes(token));
            return stream;
        }
    }

    /// <summary>A message on the agent's control connection. Absent fields are null / 0.</summary>
    [DataContract]
    public sealed class AgentMessage
    {
        [DataMember(EmitDefaultValue = false)] public string Type;
        [DataMember(EmitDefaultValue = false)] public int Version;
        [DataMember(EmitDefaultValue = false)] public string Computer;
        [DataMember(EmitDefaultValue = false)] public List<RemotePluginInfo> Plugins;
        [DataMember(EmitDefaultValue = false)] public string PluginId;
        [DataMember(EmitDefaultValue = false)] public string Token;
        [DataMember(EmitDefaultValue = false)] public string Reason;
        // Phase 16
        [DataMember(EmitDefaultValue = false)] public List<string> Features;
        [DataMember(EmitDefaultValue = false)] public bool On;
        [DataMember(EmitDefaultValue = false)] public string Path;
        [DataMember(EmitDefaultValue = false)] public List<string> Folders;
        [DataMember(EmitDefaultValue = false)] public HealthInfo Health;
    }

    /// <summary>A plugin an agent offers: its manifest's public part, and its icon (PNG bytes, may be null).</summary>
    [DataContract]
    public sealed class RemotePluginInfo
    {
        [DataMember(EmitDefaultValue = false)] public string Id;
        [DataMember(EmitDefaultValue = false)] public string Name;
        [DataMember(EmitDefaultValue = false)] public string Version;
        [DataMember(EmitDefaultValue = false)] public double DefaultWidth;
        [DataMember(EmitDefaultValue = false)] public double DefaultHeight;
        [DataMember(EmitDefaultValue = false)] public bool ProcessPerInstance;
        [DataMember(EmitDefaultValue = false)] public bool KeepAlive;
        /// <summary>Phase 42: the manifest's window options (left out before, so a remote plugin lost them). Older agents don't send them.</summary>
        [DataMember(EmitDefaultValue = false)] public bool TitleBar, RightClick, AllKeys;
        /// <summary>The icon as base64 PNG (at most <see cref="MaxIconBase64"/> characters; bigger ones are left out).</summary>
        [DataMember(EmitDefaultValue = false)] public string IconPng;

        public const int MaxIconBase64 = 96 * 1024;
    }
}
