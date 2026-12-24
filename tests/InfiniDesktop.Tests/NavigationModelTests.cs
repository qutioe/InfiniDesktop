using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniDesktop.Navigation;
using Xunit;

namespace InfiniDesktop.Tests
{
    public sealed class NavigationModelTests : IDisposable
    {
        // A fake world: "home" (the Desktop) with subfolders, plus a fake "drive" root, all inside a temp directory.
        private readonly string _root = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        private readonly string _home, _drive;
        private readonly NavigationModel _nav;

        public NavigationModelTests()
        {
            _home = Path.Combine(_root, "Desktop");
            _drive = Path.Combine(_root, "DriveX");
            foreach (var d in new[] { "Alpha", "Beta", "Gamma", "Beta\\Inner" }) Directory.CreateDirectory(Path.Combine(_home, d));
            var hidden = Directory.CreateDirectory(Path.Combine(_home, "Hidden"));
            hidden.Attributes |= FileAttributes.Hidden;
            Directory.CreateDirectory(Path.Combine(_drive, "Data"));
            _nav = new NavigationModel(_home, topLevel: () => new List<string> { NavigationModel.Normalize(_home), NavigationModel.Normalize(_drive) });
        }

        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

        private string H(string sub) => NavigationModel.Normalize(Path.Combine(_home, sub));

        [Fact]
        public void Home_and_top_level_entries_have_no_parent()
        {
            Assert.Null(_nav.Parent(_home));
            Assert.Equal(H("Beta"), _nav.Parent(H("Beta\\Inner")));
            Assert.Equal(NavigationModel.Normalize(_home), _nav.Parent(H("Alpha")));
        }

        [Fact]
        public void Siblings_are_visible_subfolders_in_name_order_and_wrap()
        {
            Assert.Equal(H("Beta"), _nav.Sibling(H("Alpha"), +1));
            Assert.Equal(H("Gamma"), _nav.Sibling(H("Beta"), +1));
            Assert.Equal(H("Alpha"), _nav.Sibling(H("Gamma"), +1));  // wraps forward
            Assert.Equal(H("Gamma"), _nav.Sibling(H("Alpha"), -1));  // wraps backward
            Assert.DoesNotContain(H("Hidden"), new[] { _nav.Sibling(H("Gamma"), +1), _nav.Sibling(H("Alpha"), -1) });
        }

        [Fact]
        public void An_only_child_is_its_own_sibling()
        {
            Assert.Equal(H("Beta\\Inner"), _nav.Sibling(H("Beta\\Inner"), +1));
        }

        [Fact]
        public void Top_level_siblings_cycle_through_the_stack()
        {
            Assert.Equal(NavigationModel.Normalize(_drive), _nav.Sibling(_home, +1));
            Assert.Equal(NavigationModel.Normalize(_home), _nav.Sibling(_drive, +1));
        }

        [Fact]
        public void Breadcrumb_runs_from_the_top_level_entry_down()
        {
            var crumbs = _nav.Breadcrumb(H("Beta\\Inner"));
            Assert.Equal(new[] { "Desktop", "Beta", "Inner" }, crumbs.Select(c => c.label));
            Assert.Equal(H("Beta"), crumbs[1].path);
        }

        [Fact]
        public void Real_drive_roots_label_as_the_drive_letter()
        {
            var nav = new NavigationModel(_home);
            Assert.Equal("C:", nav.Label(@"C:\"));
            Assert.Null(nav.Parent(@"C:\"));
            Assert.Equal(@"C:\", nav.Parent(@"C:\Windows"));
            Assert.Contains(@"C:\", nav.TopLevel);
            Assert.Equal(NavigationModel.Normalize(_home), nav.TopLevel[0]); // home always first
        }
    }
}
