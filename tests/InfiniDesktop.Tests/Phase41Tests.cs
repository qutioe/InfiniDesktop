using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using InfiniDesktop.PluginHarness;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>
    /// Phase 41: the C++ and Python plugin SDKs, the plugin harness, and Python plugins in InfiniDesktop. The examples are
    /// run through the harness (a stand-in InfiniDesktop), as are the C# plugins, so the three SDKs are checked against one
    /// another. Python and g++ are found on this computer; without them those tests check nothing (and say so).
    /// </summary>
    [Collection("log file")] // one test points Log.FilePath elsewhere, as LogTests do: not in parallel
    public sealed class Phase41Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public Phase41Tests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static string Repo
        {
            get
            {
                var d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                while (d != null && !File.Exists(Path.Combine(d.FullName, "InfiniDesktop.sln"))) d = d.Parent;
                return d?.FullName ?? throw new InvalidOperationException("repository not found");
            }
        }

        private static string Gpp => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(p => Path.Combine(p.Trim(), "g++.exe")).FirstOrDefault(File.Exists);

        private string CopyExample(string language, string name)
        {
            string from = Path.Combine(Repo, "sdk", language, "examples", name), to = Path.Combine(_dir, language + "-" + name);
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from).Where(f => !f.EndsWith(".exe"))) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
            return to;
        }

        private static void AssertPassed(HarnessResult r, string what)
        {
            Assert.True(r.Passed, what + ": " + string.Join("; ", r.Errors) + (r.Output.Length > 0 ? "\n" + r.Output : ""));
            Assert.Empty(r.Warnings);
            Assert.True(r.Presents.TryGetValue(Harness.A, out int a) && a >= 2, what + ": window A drawn on attach and on resize");
            Assert.True(r.Presents.TryGetValue(Harness.B, out int b) && b >= 1, what + ": window B drawn");
        }

        // ───────── Python plugins in InfiniDesktop ─────────

        [Fact]
        public void A_python_script_is_started_through_python_and_an_exe_as_it_is()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "py"));
            File.WriteAllText(Path.Combine(_dir, "py", "w.py"), "");
            var m = new PluginManifest { Folder = Path.Combine(_dir, "py"), Executable = "w.py" };
            Assert.True(m.IsPythonScript);
            if (PythonLocator.Find() is var (python, prefix))
            {
                var start = m.StartInfo("--pipe X");
                Assert.Equal(python, start.FileName);
                Assert.Equal($"{prefix}\"{m.ExecutablePath}\" --pipe X", start.Arguments);
                Assert.False(start.UseShellExecute);
                Assert.True(start.CreateNoWindow);
                Assert.Equal(m.Folder, start.WorkingDirectory);
            }
            var exe = new PluginManifest { Folder = _dir, Executable = "Thing.exe" };
            Assert.False(exe.IsPythonScript);
            Assert.Equal(Path.Combine(_dir, "Thing.exe"), exe.StartInfo("--pipe X").FileName);
            Assert.Equal("--pipe X", exe.StartInfo("--pipe X").Arguments);
            Assert.True(PluginManifest.IsPython("A.PYW"));
        }

        [Fact]
        public void Python_is_looked_for_in_the_launcher_first_and_the_store_aliases_last()
        {
            var c = PythonLocator.Candidates(@"C:\U\AppData\Local", @"C:\Windows",
                @"C:\Users\u\AppData\Local\Microsoft\WindowsApps;C:\Py312\;""C:\Other""").ToList();
            Assert.Equal((@"C:\U\AppData\Local\Programs\Python\Launcher\pyw.exe", "-3 "), c[0]);
            Assert.Equal((@"C:\Windows\pyw.exe", "-3 "), c[1]);
            Assert.Equal(@"C:\Py312\pythonw.exe", c.First(x => x.prefix == "").path);
            Assert.EndsWith(@"WindowsApps\python.exe", c.Last().path);
            Assert.DoesNotContain(c.Take(c.Count - 2), x => x.path.Contains("WindowsApps"));
        }

        [Fact]
        public void Editing_a_python_plugins_code_asks_again()
        {
            string folder = Path.Combine(_dir, "trust");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "main.py"), "print(1)");
            File.WriteAllText(Path.Combine(folder, "helper.py"), "x = 1");
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "a");
            var m = new PluginManifest { Folder = folder, Executable = "main.py", Id = "t" };
            string first = PluginTrust.Fingerprint(m, fresh: true);
            Assert.NotNull(first);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "b"); // not code
            Assert.Equal(first, PluginTrust.Fingerprint(m, fresh: true));
            File.WriteAllText(Path.Combine(folder, "helper.py"), "x = 2");
            Assert.NotEqual(first, PluginTrust.Fingerprint(m, fresh: true));
            Assert.True(PluginTrust.Fingerprinted(new PluginManifest { Folder = folder, Executable = "run.cmd" }, Path.Combine(folder, "run.cmd")));
        }

        [Fact]
        public void InfiniDesktop_runs_a_python_plugin_and_logs_what_it_writes_to_stderr()
        {
            if (PythonLocator.Find() == null) return;
            string folder = CopyExample("python", "Clock");
            var m = PluginManifest.Load(folder);
            Assert.NotNull(m);
            var got = new System.Collections.Concurrent.BlockingCollection<PluginSdk.PluginMessage>();
            using (var p = new PluginProcess(m, m.Id))
            {
                p.MessageReceived += got.Add;
                p.Start();
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (p.State != PluginState.Running && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(20);
                Assert.Equal(PluginState.Running, p.State);
                Assert.Equal("Clock (Python)", p.Name); // from its hello
                p.Send(new PluginSdk.PluginMessage { Type = PluginSdk.Protocol.Attach, Instance = "w1", Width = 260, Height = 120, Scale = 1 });
                PluginSdk.PluginMessage present = null;
                while (DateTime.UtcNow < deadline && got.TryTake(out var msg, 1000)) if (msg.Type == PluginSdk.Protocol.Present) { present = msg; break; }
                Assert.NotNull(present);
                Assert.Equal("w1", present.Instance);
                Assert.Contains(present.Ops, o => o.Kind == PluginSdk.DrawKind.Text && o.Text.Contains(":"));
            }

            // A script that fails at once: its traceback reaches the log.
            File.WriteAllText(Path.Combine(folder, "clock.py"), "raise RuntimeError('the traceback should reach the log')\n");
            string log = Path.Combine(_dir, "test.log");
            string oldLog = Log.FilePath;
            Log.FilePath = log;
            try
            {
                using (var p = new PluginProcess(PluginManifest.Load(folder), "x"))
                {
                    p.Start();
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    string text = "";
                    while (DateTime.UtcNow < deadline && !text.Contains("should reach the log"))
                    {
                        System.Threading.Thread.Sleep(100);
                        Log.Flush();
                        try { text = File.ReadAllText(log); } catch (IOException) { }
                    }
                    Assert.Contains("(stderr): RuntimeError: the traceback should reach the log", text);
                }
            }
            finally { Log.FilePath = oldLog; }
        }

        // ───────── The SDKs, through the harness ─────────

        [Fact]
        public void Each_python_example_carries_the_same_module()
        {
            byte[] module = File.ReadAllBytes(Path.Combine(Repo, "sdk", "python", "infinidesktop_plugin.py"));
            foreach (var dir in Directory.GetDirectories(Path.Combine(Repo, "sdk", "python", "examples")))
                Assert.True(module.SequenceEqual(File.ReadAllBytes(Path.Combine(dir, "infinidesktop_plugin.py"))),
                    $"{dir}: its infinidesktop_plugin.py differs from sdk/python's (copy it again)");
        }

        [Fact]
        public void The_python_examples_pass_the_harness()
        {
            if (PythonLocator.Find() == null) return; // no Python here: nothing to run
            Parallel.ForEach(new[] { "Clock", "Counter" }, name =>
            {
                var r = Harness.Run(CopyExample("python", name));
                AssertPassed(r, "Python " + name);
                Assert.Equal(name + " (Python)", r.PluginName);
            });
        }

        [Fact]
        public void The_cpp_examples_build_and_pass_the_harness()
        {
            string gpp = Gpp;
            if (gpp == null) return; // no MinGW here
            Parallel.ForEach(new[] { "Clock", "Counter", "Plasma" }, name =>
            {
                string folder = CopyExample("cpp", name);
                // The examples include "../../InfiniDesktopPlugin.h": build them where they are, into the copy.
                string source = Path.Combine(Repo, "sdk", "cpp", "examples", name, name + ".cpp");
                var p = Process.Start(new ProcessStartInfo(gpp, $"-std=c++17 -O0 -Wall -Werror -static -o \"{Path.Combine(folder, name + ".exe")}\" \"{source}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                });
                string errors = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.True(p.ExitCode == 0, $"g++ {name}: {errors}");
                var r = Harness.Run(folder);
                AssertPassed(r, "C++ " + name);
                Assert.Equal(name + " (C++)", r.PluginName);
            });
        }

        [Fact]
        public void The_harness_catches_a_plugin_that_breaks_the_rules()
        {
            if (PythonLocator.Find() == null) return;
            string folder = Path.Combine(_dir, "bad");
            Directory.CreateDirectory(folder);
            File.Copy(Path.Combine(Repo, "sdk", "python", "infinidesktop_plugin.py"), Path.Combine(folder, "infinidesktop_plugin.py"));
            File.WriteAllText(Path.Combine(folder, "plugin.json"), "{\"id\":\"bad\",\"executable\":\"bad.py\"}");
            File.WriteAllText(Path.Combine(folder, "bad.py"),
                "import sys\n" +
                "import infinidesktop_plugin as idp\n" +
                "class Bad(idp.Plugin):\n" +
                "    name = 'Bad'\n" +
                "    def on_attach(self, w):\n" +
                "        self.send('storeImage', binary=b'1234', ImageId=7, Width=2, Height=2)\n" + // 4 bytes, not 16
                "        w.present([idp.rect(0, 0, 10, 10, 0x00FF0000), idp.picture(99, 0, 0, 5, 5)])\n" + // alpha 0; unknown picture
                "        self.send('presnt', Instance=w.id)\n" + // a typo
                "    def on_resize(self, w):\n" +
                "        raise RuntimeError('boom')\n" + // logged, not fatal
                "sys.exit(Bad().run())\n");
            var r = Harness.Run(folder);
            Assert.False(r.Passed);
            Assert.Contains(r.Errors, e => e.Contains("storeImage 7") && e.Contains("expected width·height·4 = 16"));
            Assert.Contains(r.Warnings, w => w.Contains("alpha is 0"));
            Assert.Contains(r.Warnings, w => w.Contains("picture 99"));
            Assert.Contains(r.Warnings, w => w.Contains("\"presnt\""));
            Assert.Contains(r.Warnings, w => w.Contains("drawn again after a resize"));
            Assert.Contains(r.Logs, l => l.Contains("boom")); // the failed handler is logged, and it keeps going
        }

        [Fact]
        public void The_bundled_csharp_plugins_pass_the_harness_too()
        {
            string plugins = Path.Combine(Repo, "bin", "Debug", "net48", "plugins");
            if (!Directory.Exists(plugins)) return; // not built here
            foreach (var name in new[] { "ImageViewer", "NetSpeed", "DocumentViewer" })
            {
                string folder = Path.Combine(plugins, name);
                if (!File.Exists(Path.Combine(folder, "plugin.json"))) continue;
                var r = Harness.Run(folder);
                Assert.True(r.Passed, name + ": " + string.Join("; ", r.Errors));
            }
        }
    }
}
