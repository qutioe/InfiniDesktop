using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DualProbe
{
    /// <summary>
    /// The probe's findings: printed, saved as a text file, and added as one line to results.csv (so runs in different
    /// modes line up for comparison), all in Documents\DualProbe.
    /// </summary>
    internal sealed class Report
    {
        private readonly StringBuilder _text = new StringBuilder();
        private readonly Dictionary<string, string> _csv = new Dictionary<string, string>();
        private readonly List<string> _columns = new List<string>();
        private string _mode = "unknown";

        public string Text => _text.ToString();
        public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DualProbe");

        private void Csv(string column, string value) { if (!_columns.Contains(column)) _columns.Add(column); _csv[column] = value; }
        private static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.0", CultureInfo.InvariantCulture);

        public void Header(Status s, string input, Program.Card card, Capture capture)
        {
            _mode = Program.Describe(s);
            string renderer = s.Plugin ? InfiniDesktopRenderer() : "";
            int hz = RefreshRate(capture);
            _text.AppendLine($"DualProbe · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            _text.AppendLine($"Mode: DualTest {_mode}{(renderer.Length > 0 ? $" (InfiniDesktop's renderer: {renderer})" : "")}");
            _text.AppendLine($"Input: {input} · monitor {capture.Bounds} at {(hz > 0 ? hz + " Hz" : "? Hz")} · card scale {card.Scale:0.##}");
            _text.AppendLine();
            Csv("time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            Csv("mode", _mode);
            Csv("renderer", renderer);
            Csv("input", input);
            Csv("monitor Hz", hz.ToString(CultureInfo.InvariantCulture));
        }

        public void Delays(List<Program.Delay> delays)
        {
            _text.AppendLine($"1. Delay: press → screen ({delays.Count} presses, animation off)");
            if (delays.Count == 0) { _text.AppendLine("   no press was seen on screen"); _text.AppendLine(); return; }
            Line("total", delays.Select(d => d.Total), "delay");
            Line("  getting to DualTest", delays.Select(d => d.Inbound), "to app");
            Line("  inside DualTest", delays.Select(d => d.InApp), "in app");
            Line("  DualTest → screen", delays.Select(d => d.Outbound), "to screen");
            _text.AppendLine();
        }

        private void Line(string label, IEnumerable<double> values, string csv)
        {
            var v = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
            if (v.Count == 0) { _text.AppendLine($"   {label,-24} –"); return; }
            double median = Pct(v, 50), p90 = Pct(v, 90);
            _text.AppendLine($"   {label,-24} median {median,6:0.0} ms   90% {p90,6:0.0} ms   min {v[0],6:0.0}   max {v[v.Count - 1],6:0.0}");
            Csv(csv + " median ms", F(median));
            if (csv == "delay") Csv("delay 90% ms", F(p90));
        }

        public void Smoothness(Program.Motion m)
        {
            _text.AppendLine($"2. Smoothness: the moving block, {m.Seconds:0} s");
            if (m.Updates < 2) { _text.AppendLine("   the block didn't move on screen"); _text.AppendLine(); return; }
            double rate = m.Updates / m.Seconds;
            double mean = m.Gaps.Average(), sd = Sd(m.Gaps), errSd = Sd(m.Errors);
            var gaps = m.Gaps.OrderBy(x => x).ToList();
            _text.AppendLine($"   moved on screen        {rate:0.0} times a second");
            _text.AppendLine($"   time between moves     mean {mean:0.0} ms   spread (sd) {sd:0.0} ms   95% {Pct(gaps, 95):0.0} ms   max {gaps[gaps.Count - 1]:0.0} ms");
            _text.AppendLine($"   unevenness             {errSd:0.0} ms (sd of each step's motion against its time on screen; 0 = perfectly even)");
            _text.AppendLine($"   frames never shown     {m.Missed / m.Seconds:0.0} a second (presented, but replaced by a newer one before the screen showed them)");
            _text.AppendLine();
            Csv("moves/s", F(rate));
            Csv("gap sd ms", F(sd));
            Csv("unevenness ms", F(errSd));
        }

        public void Resources(string when, List<Usage> usage)
        {
            _text.AppendLine($"3. Resources, {when}");
            foreach (var u in usage.GroupBy(u => u.Name).Select(g => new Usage
            {
                Name = g.Key, CpuPercent = g.Sum(x => x.CpuPercent), WorkingSetMB = g.Sum(x => x.WorkingSetMB), PrivateMB = g.Sum(x => x.PrivateMB),
                GpuPercent = g.All(x => x.GpuPercent < 0) ? -1 : g.Where(x => x.GpuPercent >= 0).Sum(x => x.GpuPercent), Threads = g.Sum(x => x.Threads),
            }))
            {
                _text.AppendLine($"   {u.Name,-18} CPU {u.CpuPercent,5:0.0}% of a core   GPU {(u.GpuPercent < 0 ? "  –" : u.GpuPercent.ToString("0.0", CultureInfo.CurrentCulture)),5}%   memory {u.WorkingSetMB,6:0} MB (private {u.PrivateMB:0} MB)   threads {u.Threads}");
                string key = u.Name.Split(' ')[0] + " " + when;
                Csv(key + " CPU%", F(u.CpuPercent));
                Csv(key + " GPU%", u.GpuPercent < 0 ? "" : F(u.GpuPercent));
                if (when == "animating") Csv(u.Name.Split(' ')[0] + " MB", F(u.WorkingSetMB));
            }
            _text.AppendLine();
        }

        public void Save()
        {
            if (_text.Length == 0) return;
            try
            {
                Directory.CreateDirectory(Folder);
                string safe = string.Concat(_mode.Select(c => char.IsLetterOrDigit(c) ? c : ' ')).Trim().Replace("  ", " ");
                string file = Path.Combine(Folder, $"{DateTime.Now:yyyy-MM-dd HHmmss} {safe}.txt");
                File.WriteAllText(file, _text.ToString(), Encoding.UTF8);
                string csv = Path.Combine(Folder, "results.csv");
                // A header line whenever the columns differ from the file's last one (e.g. a run without InfiniDesktop).
                string header = string.Join(",", _columns.Select(Quote));
                string lastHeader = File.Exists(csv) ? File.ReadLines(csv).LastOrDefault(l => l.StartsWith("\"time\"", StringComparison.Ordinal)) : null;
                using (var w = new StreamWriter(csv, append: true, Encoding.UTF8))
                {
                    if (lastHeader != header) w.WriteLine(header);
                    w.WriteLine(string.Join(",", _columns.Select(c => Quote(_csv[c]))));
                }
                Console.WriteLine($"Saved: {file}");
                Console.WriteLine($"Added to: {csv}");
            }
            catch (Exception ex) { Console.WriteLine("Couldn't save the report: " + ex.Message); }
        }

        private static string Quote(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        private static double Pct(List<double> sorted, double p) =>
            sorted.Count == 0 ? double.NaN : sorted[Math.Min(sorted.Count - 1, (int)Math.Round(p / 100.0 * (sorted.Count - 1)))];

        private static double Sd(List<double> v)
        {
            if (v.Count < 2) return 0;
            double mean = v.Average();
            return Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / v.Count);
        }

        /// <summary>InfiniDesktop's "Renderer" setting (Auto, SwapChain or WPF), for the record.</summary>
        private static string InfiniDesktopRenderer()
        {
            try
            {
                string text = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniDesktop", "settings.json"));
                var m = System.Text.RegularExpressions.Regex.Match(text, "\"Renderer\"\\s*:\\s*\"([^\"]*)\"");
                return m.Success ? m.Groups[1].Value : "Auto";
            }
            catch (IOException) { return "?"; }
        }

        // The monitor's refresh rate (EnumDisplaySettings on the monitor at the card's position).
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX { public int cbSize; public int l, t, r, b, wl, wt, wr, wb; public int dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra; public int dmFields;
            public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels; public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }
        [StructLayout(LayoutKind.Sequential)] private struct PT { public int X, Y; }
        [DllImport("user32")] private static extern IntPtr MonitorFromPoint(PT p, int flags);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);

        private static int RefreshRate(Capture capture)
        {
            var mon = MonitorFromPoint(new PT { X = capture.Bounds.Left + 1, Y = capture.Bounds.Top + 1 }, 2);
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(mon, ref info)) return 0;
            var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            return EnumDisplaySettings(info.szDevice, -1, ref dm) ? dm.dmDisplayFrequency : 0;
        }
    }
}
