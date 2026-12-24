using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniDesktop.Navigation;
using InfiniDesktop.Virtual;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 7: rules, the virtual desktop store, navigation through virtual desktops, file identity.</summary>
    public class VirtualDesktopTests
    {
        private static readonly DateTime Now = new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);

        private static Entry File(string path, double createdDaysAgo, double modifiedDaysAgo = -1, bool hidden = false) => new Entry
        {
            Path = path, CreatedUtc = Now.AddDays(-createdDaysAgo), ModifiedUtc = Now.AddDays(-(modifiedDaysAgo < 0 ? createdDaysAgo : modifiedDaysAgo)), Hidden = hidden,
        };

        private static Entry Dir(string path) => new Entry { Path = path, IsDirectory = true };

        private static Func<string, IEnumerable<Entry>> Tree(Dictionary<string, Entry[]> dirs) =>
            d => dirs.TryGetValue(d, out var e) ? e : throw new DirectoryNotFoundException(d);

        private static readonly Func<string, DateTime, bool> NoneAcknowledged = (p, c) => false;

        // ───────────────────────── Rules (B1, B4) ─────────────────────────

        [Theory]
        [InlineData("*.pdf", "a.PDF", true)]
        [InlineData("pdf", "a.pdf", true)]
        [InlineData(".pdf", "a.pdf", true)]
        [InlineData("pdf", "pdf.txt", false)]
        [InlineData("report*; *.txt", "report 2.docx", true)]
        [InlineData("report*, *.txt", "notes.txt", true)]
        [InlineData("a?c.md", "abc.md", true)]
        [InlineData("a?c.md", "abbc.md", false)]
        [InlineData("notes.txt", "notes.txt", true)]
        public void Patterns_match_like_explorer(string patterns, string name, bool match) =>
            Assert.Equal(match, RuleMatcher.Patterns(patterns).Any(r => r.IsMatch(name)));

        [Fact]
        public void A_rule_lists_matching_files_newest_first_and_skips_hidden_and_excluded()
        {
            var tree = Tree(new Dictionary<string, Entry[]>
            {
                [@"C:\Docs"] = new[] { File(@"C:\Docs\old.pdf", 30), File(@"C:\Docs\new.pdf", 1), File(@"C:\Docs\x.txt", 1),
                                        File(@"C:\Docs\h.pdf", 1, hidden: true), File(@"C:\Docs\gone.pdf", 2), Dir(@"C:\Docs\Sub") },
                [@"C:\Docs\Sub"] = new[] { File(@"C:\Docs\Sub\deep.pdf", 0.5) },
            });
            var rule = new RuleRecord { Patterns = "pdf", Excluded = new List<string> { @"C:\Docs\gone.pdf" } }.Sanitized();
            var found = RuleMatcher.Evaluate(rule, new[] { @"C:\Docs" }, Now, NoneAcknowledged, tree).Select(m => m.Path).ToList();
            Assert.Equal(new[] { @"C:\Docs\new.pdf", @"C:\Docs\old.pdf" }, found);

            rule.Subfolders = true;
            found = RuleMatcher.Evaluate(rule, new[] { @"C:\Docs" }, Now, NoneAcknowledged, tree).Select(m => m.Path).ToList();
            Assert.Equal(@"C:\Docs\Sub\deep.pdf", found[0]);
        }

        [Fact]
        public void Age_and_count_limits_apply()
        {
            var entries = Enumerable.Range(0, 20).Select(i => File($@"C:\D\f{i}.txt", i)).ToArray();
            var tree = Tree(new Dictionary<string, Entry[]> { [@"C:\D"] = entries });
            var rule = new RuleRecord { ModifiedWithinDays = 5, MaxCount = 3 }.Sanitized();
            var found = RuleMatcher.Evaluate(rule, new[] { @"C:\D" }, Now, NoneAcknowledged, tree);
            Assert.Equal(new[] { @"C:\D\f0.txt", @"C:\D\f1.txt", @"C:\D\f2.txt" }, found.Select(m => m.Path));
        }

        [Fact]
        public void Subfolders_stop_at_three_levels()
        {
            var dirs = new Dictionary<string, Entry[]>();
            string d = @"C:\R";
            for (int level = 0; level <= 5; level++)
            {
                string child = d + @"\L" + (level + 1);
                dirs[d] = new[] { File(d + @"\f.txt", 1), Dir(child) };
                d = child;
            }
            var rule = new RuleRecord { Subfolders = true }.Sanitized();
            var found = RuleMatcher.Evaluate(rule, new[] { @"C:\R" }, Now, NoneAcknowledged, Tree(dirs));
            Assert.Equal(RuleRecord.Depth + 1, found.Count); // the root plus three levels below it
        }

        [Fact]
        public void Unreadable_folders_are_skipped()
        {
            var rule = new RuleRecord().Sanitized();
            var found = RuleMatcher.Evaluate(rule, new[] { @"C:\Missing" }, Now, NoneAcknowledged, Tree(new Dictionary<string, Entry[]>()));
            Assert.Empty(found);
        }

        // ───────────────────────── New-files bins (C1, C2) ─────────────────────────

        private static List<string> Bin(string expiry, Func<string, DateTime, bool> ack, long ruleMadeTicks = 0)
        {
            var tree = Tree(new Dictionary<string, Entry[]>
            {
                [@"C:\Dl"] = new[] { File(@"C:\Dl\today.zip", 0.1), File(@"C:\Dl\week.zip", 6), File(@"C:\Dl\month.zip", 30, 0.1), File(@"C:\Dl\seen.zip", 1) },
            });
            var rule = new RuleRecord { NewFiles = true, Expiry = expiry, Days = 7, CreatedTicks = ruleMadeTicks > 0 ? ruleMadeTicks : Now.AddDays(-60).Ticks }.Sanitized();
            return RuleMatcher.Evaluate(rule, new[] { @"C:\Dl" }, Now, ack, tree).Select(m => Path.GetFileName(m.Path)).ToList();
        }

        private static readonly Func<string, DateTime, bool> SeenAcknowledged = (p, c) => p.EndsWith("seen.zip");

        [Fact]
        public void A_bin_goes_by_creation_time_not_modification()
        {
            Assert.DoesNotContain("month.zip", Bin("Either", NoneAcknowledged)); // modified today, created a month ago
        }

        [Fact]
        public void Bin_expiry_policies()
        {
            Assert.Equal(new[] { "today.zip", "week.zip" }, Bin("Either", SeenAcknowledged));
            Assert.Equal(new[] { "today.zip", "seen.zip", "week.zip" }, Bin("Days", SeenAcknowledged));
            Assert.Equal(new[] { "today.zip", "week.zip", "month.zip" }, Bin("Acknowledged", SeenAcknowledged));
            // "Only when acknowledged" counts files that arrived after the bin was made.
            Assert.Equal(new[] { "today.zip" }, Bin("Acknowledged", SeenAcknowledged, Now.AddDays(-0.5).Ticks));
        }

        [Fact]
        public void Bin_matches_are_marked_new()
        {
            var tree = Tree(new Dictionary<string, Entry[]> { [@"C:\Dl"] = new[] { File(@"C:\Dl\a.zip", 1) } });
            var bin = RuleMatcher.Evaluate(new RuleRecord { NewFiles = true }.Sanitized(), new[] { @"C:\Dl" }, Now, NoneAcknowledged, tree);
            var plain = RuleMatcher.Evaluate(new RuleRecord().Sanitized(), new[] { @"C:\Dl" }, Now, NoneAcknowledged, tree);
            Assert.True(bin.Single().IsNew);
            Assert.False(plain.Single().IsNew);
        }

        [Fact]
        public void Only_acknowledgeable_bins_offer_dismiss()
        {
            var tree = Tree(new Dictionary<string, Entry[]> { [@"C:\Dl"] = new[] { File(@"C:\Dl\a.zip", 1) } });
            Assert.True(RuleMatcher.Evaluate(new RuleRecord { NewFiles = true, Expiry = "Either" }.Sanitized(), new[] { @"C:\Dl" }, Now, NoneAcknowledged, tree).Single().Dismissable);
            Assert.False(RuleMatcher.Evaluate(new RuleRecord { NewFiles = true, Expiry = "Days" }.Sanitized(), new[] { @"C:\Dl" }, Now, NoneAcknowledged, tree).Single().Dismissable);
        }

        [Fact]
        public void A_snapshot_does_not_share_its_lists()
        {
            var r = new RuleRecord { Folders = new List<string> { "a" }, Excluded = new List<string> { "x" } }.Sanitized();
            var s = r.Snapshot();
            r.Excluded.Add("y");
            r.Folders.Add("b");
            Assert.Single(s.Excluded);
            Assert.Single(s.Folders);
        }

        [Fact]
        public void A_desktop_whose_folder_is_gone_moves_to_the_top_level()
        {
            string dir = Path.Combine(Path.GetTempPath(), "id-vd-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new VirtualDesktopStore(dir);
                var rec = store.Create("Lost", @"C:\No\Such\Folder\Anywhere");
                Assert.Contains(store.TopLevel, r => r.Id == rec.Id);
                Assert.Null(store.ParentOf(rec.Id));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void Rule_values_are_sanitized()
        {
            var r = new RuleRecord { Expiry = "Whenever", Days = -3, MaxCount = 99999, ModifiedWithinDays = double.NaN, Folders = null, Excluded = null }.Sanitized();
            Assert.Equal("Either", r.Expiry);
            Assert.Equal(7, r.Days);
            Assert.Equal(RuleRecord.Limit, r.MaxCount);
            Assert.Equal(0, r.ModifiedWithinDays);
            Assert.NotNull(r.Folders);
            Assert.NotNull(r.Excluded);
        }

        // ───────────────────────── Store (A2) ─────────────────────────

        [Fact]
        public void Store_saves_and_reloads_desktops_with_members_rules_and_layout()
        {
            string dir = Path.Combine(Path.GetTempPath(), "id-vd-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new VirtualDesktopStore(dir);
                int changes = 0;
                store.Changed += () => changes++;
                string parent = Path.Combine(dir, "Projects");
                Directory.CreateDirectory(parent);
                var rec = store.Create("Work", parent, r =>
                {
                    r.Members.Add(new MemberRecord { Path = @"C:\a.txt" });
                    r.Rules.Add(new RuleRecord { Patterns = "*.pdf", Folders = new List<string> { @"C:\Docs" } });
                });
                rec.Layout.CameraX = 123;
                store.Save(rec);
                store.Rename(VirtualPaths.For(rec.Id), "Work stuff");
                Assert.Equal(2, changes);

                var again = new VirtualDesktopStore(dir);
                var loaded = again.Get(VirtualPaths.For(rec.Id));
                Assert.Equal("Work stuff", loaded.Name);
                Assert.Equal(parent, loaded.Parent);
                Assert.Equal(@"C:\a.txt", loaded.Members.Single().Path);
                Assert.Equal("*.pdf", loaded.Rules.Single().Patterns);
                Assert.Equal(123, loaded.Layout.CameraX);
                Assert.Single(again.ChildrenOf(parent + "\\"));
                Assert.Empty(again.TopLevel);

                again.Delete(rec.Id);
                Assert.Empty(new VirtualDesktopStore(dir).All);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ───────────────────────── Navigation (A1, A7) ─────────────────────────

        private static NavigationModel Nav()
        {
            var subs = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\Users\u\Desktop"] = new[] { @"C:\Users\u\Desktop\Projects" },
                [@"C:\Users\u\Desktop\Projects"] = new string[0],
            };
            return new NavigationModel(@"C:\Users\u\Desktop", () => new List<string> { @"C:\Users\u\Desktop", @"D:\" }, f => subs.TryGetValue(f, out var s) ? s : new string[0])
            {
                VirtualTopLevel = () => new[] { "vd:top" },
                VirtualChildren = f => NavigationModel.Same(f, @"C:\Users\u\Desktop\Projects") ? new[] { "vd:inner" } : new string[0],
                VirtualParent = v => v == "vd:inner" ? @"C:\Users\u\Desktop\Projects" : null,
                VirtualName = v => v == "vd:inner" ? "Inner" : "Top",
            };
        }

        [Fact]
        public void Top_level_virtual_desktops_join_the_stack()
        {
            var nav = Nav();
            Assert.Equal(new[] { @"C:\Users\u\Desktop", @"D:\", "vd:top" }, nav.TopLevel);
            Assert.Equal("vd:top", nav.Sibling(@"D:\", +1));
            Assert.Equal(@"C:\Users\u\Desktop", nav.Sibling("vd:top", +1));
            Assert.Null(nav.Parent("vd:top"));
            Assert.Equal(new[] { ("Top", "vd:top") }, nav.Breadcrumb("vd:top"));
        }

        [Fact]
        public void A_virtual_desktop_inside_a_folder_is_one_of_its_children()
        {
            var nav = Nav();
            Assert.Equal(new[] { @"C:\Users\u\Desktop\Projects", "vd:inner" }.Skip(1), nav.Children(@"C:\Users\u\Desktop\Projects"));
            Assert.Equal(@"C:\Users\u\Desktop\Projects", nav.Parent("vd:inner"));
            Assert.Equal(new[] { "Desktop", "Projects", "Inner" }, nav.Breadcrumb("vd:inner").Select(c => c.label));
            Assert.Equal(@"C:\Users\u\Desktop", nav.RootOf("vd:inner"));
            Assert.Equal("vd:inner", nav.Sibling("vd:inner", +1)); // its only sibling is itself
            Assert.Empty(nav.Children("vd:inner"));
        }

        [Fact]
        public void Virtual_paths_survive_normalization()
        {
            Assert.Equal("vd:abc", NavigationModel.Normalize("vd:abc"));
            Assert.True(NavigationModel.Same("vd:ABC", "vd:abc"));
            Assert.False(NavigationModel.Same("vd:abc", @"C:\abc"));
        }

        // ───────────────────────── File identity (A6) ─────────────────────────

        [Fact]
        public void A_renamed_file_is_found_again_by_its_identity()
        {
            string dir = Path.Combine(Path.GetTempPath(), "id-fid-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string a = Path.Combine(dir, "a.txt"), b = Path.Combine(dir, "sub", "b.txt");
                System.IO.File.WriteAllText(a, "x");
                string id = FileIdentity.Of(a);
                if (id == null) return; // not NTFS here: nothing to test
                Directory.CreateDirectory(Path.GetDirectoryName(b));
                System.IO.File.Move(a, b);
                Assert.Equal(b, FileIdentity.Find(a, id), StringComparer.OrdinalIgnoreCase);
                System.IO.File.Delete(b);
                Assert.Null(FileIdentity.Find(a, id));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
