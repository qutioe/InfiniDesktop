using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Navigation;
using InfiniDesktop.Virtual;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 17: pinned folders in the stack, and Send to adding references to a virtual desktop.</summary>
    public class PinnedFolderTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "InfiniPinnedTests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        private readonly string _home, _drive, _projects, _deep;

        public PinnedFolderTests()
        {
            _home = Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
            _drive = Directory.CreateDirectory(Path.Combine(_root, "D")).FullName;
            _projects = Directory.CreateDirectory(Path.Combine(_drive, "Projects")).FullName;
            _deep = Directory.CreateDirectory(Path.Combine(_projects, "Job1234", "Drawings")).FullName;
        }

        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

        private NavigationModel Nav(params string[] pinned) =>
            new NavigationModel(_home, topLevel: () => new List<string> { NavigationModel.Normalize(_home), NavigationModel.Normalize(_drive) })
            {
                PinnedTopLevel = () => pinned,
            };

        [Fact]
        public void A_pinned_folder_comes_last_once_and_follows_the_users_order()
        {
            var nav = Nav(_projects, _projects + "\\", _drive); // a repeat, and a folder that's already in the stack
            Assert.Equal(new[] { _home, _drive, _projects }.Select(NavigationModel.Normalize), nav.TopLevel);
            nav.PreferredOrder = new[] { _projects };
            Assert.Equal(new[] { _home, _projects, _drive }.Select(NavigationModel.Normalize), nav.TopLevel);
        }

        [Fact]
        public void A_pinned_folder_is_a_root_of_its_own()
        {
            var nav = Nav(_projects);
            Assert.True(nav.IsTopLevel(_projects));
            Assert.Null(nav.Parent(_projects)); // like a drive: nothing above it
            Assert.Equal(new[] { "Projects", "Job1234", "Drawings" }, nav.Breadcrumb(_deep).Select(c => c.label));
            Assert.Equal(NavigationModel.Normalize(_drive), nav.Sibling(_projects, -1)); // wheeling cycles the stack
            // Unpinned, it's just a folder on its drive again.
            var plain = Nav();
            Assert.Equal(NavigationModel.Normalize(_drive), plain.Parent(_projects));
        }

        [Fact]
        public void Send_to_writes_references_straight_into_the_virtual_desktop_when_InfiniDesktop_isnt_running()
        {
            string store = Directory.CreateDirectory(Path.Combine(_root, "virtual")).FullName;
            var rec = new VirtualDesktopStore(store).Create("Project X", null);
            string file = Path.Combine(_deep, "plan.dwg");
            File.WriteAllText(file, "x");

            Assert.True(AddToCommand.WriteDirectly(VirtualPaths.For(rec.Id), new List<string> { file, _projects }, store));
            Assert.True(AddToCommand.WriteDirectly(VirtualPaths.For(rec.Id), new List<string> { file }, store)); // again: no duplicate
            var back = new VirtualDesktopStore(store).Get(rec.Id);
            Assert.Equal(new[] { file, _projects }, back.Members.Select(m => m.Path));
            Assert.False(AddToCommand.WriteDirectly("vd:nosuchdesk", new List<string> { file }, store));
        }

        [Fact]
        public void The_running_copy_reads_what_Send_to_hands_it()
        {
            string text = "vd:abc123\n" + _projects + "\n" + Path.Combine(_root, "gone.txt");
            IntPtr data = Marshal.StringToHGlobalUni(text), cds = Marshal.AllocHGlobal(IntPtr.Size * 3);
            try
            {
                Marshal.WriteIntPtr(cds, 0, (IntPtr)0x49444132);
                Marshal.WriteInt32(cds, IntPtr.Size, (text.Length + 1) * 2);
                Marshal.WriteIntPtr(cds, IntPtr.Size * 2, data);
                var got = AddToCommand.Read(cds);
                Assert.NotNull(got);
                Assert.Equal("vd:abc123", got.Value.vpath);
                Assert.Equal(new[] { _projects }, got.Value.paths); // things that aren't there are dropped
                Marshal.WriteIntPtr(cds, 0, (IntPtr)0x12345678);
                Assert.Null(AddToCommand.Read(cds)); // someone else's message
            }
            finally { Marshal.FreeHGlobal(cds); Marshal.FreeHGlobal(data); }
        }

        [Fact]
        public void A_virtual_desktops_Send_to_choice_is_saved()
        {
            string store = Directory.CreateDirectory(Path.Combine(_root, "virtual2")).FullName;
            var s = new VirtualDesktopStore(store);
            var rec = s.Create("Project X", null);
            rec.SendTo = true;
            s.Save(rec);
            Assert.True(new VirtualDesktopStore(store).Get(rec.Id).SendTo);
        }
    }
}
