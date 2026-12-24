using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using InfiniDesktop.PluginSdk;

namespace InfiniDesktop.Agent
{
    /// <summary>
    /// The agent's settings: the InfiniDesktop computers to connect to (addresses or names) and the port they listen on.
    /// Stored in %LOCALAPPDATA%\InfiniDesktop Agent\agent.json.
    /// </summary>
    [DataContract]
    internal sealed class AgentConfig
    {
        /// <summary>Testing: INFINI_AGENT_DATA moves all of the agent's settings (and plugin approvals) to another folder.</summary>
        public static readonly string Folder = Environment.GetEnvironmentVariable("INFINI_AGENT_DATA") is string test && test.Length > 0 ? test
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop Agent");
        public static string FilePath => Path.Combine(Folder, "agent.json");

        [DataMember(Order = 0)] public List<string> Hosts = new List<string>();
        [DataMember(Order = 1)] public int Port = AgentProtocol.DefaultPort;
        /// <summary>Phase 16: InfiniDesktop may copy files here: into <see cref="ReceiveFolder"/>, and into remote wells' folders. Off by default.</summary>
        [DataMember(Order = 2)] public bool AcceptFiles;
        /// <summary>Where dropped files land; null: Downloads.</summary>
        [DataMember(Order = 3, EmitDefaultValue = false)] public string ReceiveFolder;
        /// <summary>Explorer's Send to ▸ InfiniDesktop (NAME) shortcuts are wanted; and the ones made (to remove only those).</summary>
        [DataMember(Order = 4)] public bool SendToShortcuts;
        [DataMember(Order = 5, EmitDefaultValue = false)] public List<string> SendToMade;

        public string ReceiveFolderOrDefault => string.IsNullOrWhiteSpace(ReceiveFolder) ? FileTransfer.Downloads() : ReceiveFolder;

        public static AgentConfig Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    using (var s = JsonFiles.OpenRead(FilePath))
                    {
                        var c = (AgentConfig)new DataContractJsonSerializer(typeof(AgentConfig)).ReadObject(s);
                        c.Hosts = c.Hosts ?? new List<string>();
                        c.Hosts.RemoveAll(string.IsNullOrWhiteSpace);
                        c.SendToMade = c.SendToMade ?? new List<string>();
                        if (c.Port < 1024 || c.Port > 65535) c.Port = AgentProtocol.DefaultPort;
                        return c;
                    }
            }
            catch (Exception ex) { Log.Info("Agent settings unreadable, using defaults: " + ex.Message); }
            return new AgentConfig { SendToMade = new List<string>() };
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                using (var ms = new MemoryStream())
                {
                    new DataContractJsonSerializer(typeof(AgentConfig)).WriteObject(ms, this);
                    File.WriteAllBytes(FilePath, ms.ToArray());
                }
            }
            catch (Exception ex) { Log.Info("Saving agent settings failed: " + ex.Message); }
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext _) { Hosts = new List<string>(); Port = AgentProtocol.DefaultPort; SendToMade = new List<string>(); }
    }
}
