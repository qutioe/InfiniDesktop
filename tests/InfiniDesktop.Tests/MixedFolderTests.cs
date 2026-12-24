using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using InfiniDesktop.Shell;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>0.5: Windows' commands on files of different folders (a virtual desktop's, the Public Desktop's) hit exactly those files.</summary>
    public class MixedFolderTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniMixed." + Guid.NewGuid().ToString("N"));
        private readonly string _one, _namesake, _two;

        public MixedFolderTests()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "a"));
            Directory.CreateDirectory(Path.Combine(_dir, "b"));
            File.WriteAllText(_one = Path.Combine(_dir, "a", "one.txt"), "1");
            File.WriteAllText(_namesake = Path.Combine(_dir, "a", "two.txt"), "not chosen");
            File.WriteAllText(_two = Path.Combine(_dir, "b", "two.txt"), "2");
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        private static void OnSta(Action action)
        {
            Exception failure = null;
            var t = new Thread(() => { try { action(); } catch (Exception ex) { failure = ex; } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (failure != null) throw new Exception("On the STA thread", failure);
        }

        [Fact]
        public void Deleting_from_two_folders_leaves_a_namesake_alone()
        {
            // Before 0.5.0's release, a\two.txt went instead of b\two.txt.
            OnSta(() => Assert.True(ShellFileOperations.Recycle(new[] { _one, _two })));
            Assert.False(File.Exists(_one));
            Assert.False(File.Exists(_two));
            Assert.Equal("not chosen", File.ReadAllText(_namesake));
        }

        [Fact]
        public void Windows_menu_is_refused_for_two_folders_and_given_for_one()
        {
            OnSta(() =>
            {
                Assert.Null(ShellContextMenu.ForItems(IntPtr.Zero, new[] { _one, _two }, false));
                using (var menu = ShellContextMenu.ForItems(IntPtr.Zero, new[] { _one, _namesake }, false)) Assert.NotNull(menu);
            });
        }

        [Fact]
        public void Same_folder_looks_at_folders_only()
        {
            Assert.True(ShellVerbs.SameFolder(new[] { @"C:\A\x.txt", @"c:\a\y.txt", @"C:\A\folder\" }));
            Assert.False(ShellVerbs.SameFolder(new[] { @"C:\A\x.txt", @"C:\B\x.txt" }));
            Assert.True(ShellVerbs.SameFolder(new[] { DesktopShellIcons.RecycleBin }));
            Assert.True(ShellVerbs.SameFolder(new[] { @"D:\", }));
        }

        [Theory]
        [InlineData(true, 2)]
        [InlineData(false, 5)]
        public void Cut_and_copy_carry_the_full_paths(bool cut, int effect)
        {
            OnSta(() =>
            {
                var data = ShellVerbs.ClipboardData(new[] { _one, _two }, cut);
                Assert.Equal(new[] { _one, _two }, (string[])data.GetData(System.Windows.DataFormats.FileDrop));
                Assert.Equal(effect, BitConverter.ToInt32(((MemoryStream)data.GetData("Preferred DropEffect")).ToArray(), 0));
            });
        }
    }
}
