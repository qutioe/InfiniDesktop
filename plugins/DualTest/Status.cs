using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace DualTest
{
    /// <summary>
    /// What the app tells the probe (tools/DualProbe), in %TEMP%\DualTest\status.json: its mode, and for the last press when
    /// it arrived and when the answering frame was handed over. The times are QueryPerformanceCounter ticks, the same clock
    /// in every process, so the probe can split its measured delay into "getting here", "in the app" and "to the screen".
    /// </summary>
    [DataContract]
    internal sealed class Status
    {
        [DataMember] public int Pid = Process.GetCurrentProcess().Id;
        [DataMember] public string Delivery;
        [DataMember] public bool Plugin;
        [DataMember] public bool Animating;
        [DataMember] public long Frames;
        [DataMember] public int FramesPerSecond;
        [DataMember] public int Presses;
        [DataMember] public bool On;
        /// <summary>The last press: when it arrived here, and when the frame showing it was handed over (QPC ticks).</summary>
        [DataMember] public long PressReceived, PressHandedOver;
        [DataMember] public long QpcFrequency = Stopwatch.Frequency;

        public static readonly string FilePath = Path.Combine(Path.GetTempPath(), "DualTest", "status.json");

        public static void Write(TestCard card, Delivery delivery, bool plugin, long received = 0, long handedOver = 0)
        {
            var s = new Status
            {
                Delivery = delivery.ToString(), Plugin = plugin, Animating = card.Animating, Frames = card.Frames,
                FramesPerSecond = card.FramesPerSecond, Presses = card.Presses, On = card.On,
                PressReceived = received, PressHandedOver = handedOver,
            };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string temp = FilePath + "." + s.Pid + ".tmp";
                using (var f = File.Create(temp)) new DataContractJsonSerializer(typeof(Status)).WriteObject(f, s);
                if (File.Exists(FilePath)) File.Replace(temp, FilePath, null); else File.Move(temp, FilePath);
            }
            catch (IOException) { } // the probe was reading it: the next write will do
            catch (UnauthorizedAccessException) { }
        }
    }
}
