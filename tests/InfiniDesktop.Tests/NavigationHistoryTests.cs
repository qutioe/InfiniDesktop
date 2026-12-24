using System.Collections.Generic;
using InfiniDesktop.Navigation;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class NavigationHistoryTests
    {
        private readonly HashSet<string> _existing = new HashSet<string> { @"C:\A", @"C:\B", @"C:\C", @"C:\D" };
        private readonly NavigationHistory _h;

        public NavigationHistoryTests() { _h = new NavigationHistory { Exists = p => _existing.Contains(p) }; }

        /// <summary>Simulates the controller: a normal navigation records the folder being left.</summary>
        private string Go(string from, string to) { _h.Visited(from); return to; }

        [Fact]
        public void Back_and_forward_walk_the_visited_folders()
        {
            string cur = Go(@"C:\A", @"C:\B");
            cur = Go(cur, @"C:\C");
            Assert.Equal(@"C:\B", cur = _h.Back(cur));
            Assert.Equal(@"C:\A", cur = _h.Back(cur));
            Assert.Null(_h.Back(cur));
            Assert.Equal(@"C:\B", cur = _h.Forward(cur));
            Assert.Equal(@"C:\C", cur = _h.Forward(cur));
            Assert.Null(_h.Forward(cur));
        }

        [Fact]
        public void A_new_navigation_clears_forward()
        {
            string cur = Go(@"C:\A", @"C:\B");
            cur = _h.Back(cur);              // at A, forward = B
            Assert.True(_h.CanGoForward);
            cur = Go(cur, @"C:\D");
            Assert.False(_h.CanGoForward);
            Assert.Equal(@"C:\A", _h.Back(cur));
        }

        [Fact]
        public void Deleted_folders_are_skipped()
        {
            string cur = Go(@"C:\A", @"C:\B");
            cur = Go(cur, @"C:\C");
            _existing.Remove(@"C:\B");
            Assert.Equal(@"C:\A", _h.Back(cur));
        }

        [Fact]
        public void Repeats_are_not_stacked_and_size_is_capped()
        {
            _h.Visited(@"C:\A");
            _h.Visited(@"C:\A");
            Assert.Single(_h.BackEntries);
            for (int i = 0; i < NavigationHistory.MaxEntries + 20; i++) _h.Visited(i % 2 == 0 ? @"C:\B" : @"C:\C");
            Assert.Equal(NavigationHistory.MaxEntries, _h.BackEntries.Count);
        }

        [Fact]
        public void Stepping_onto_the_current_folder_is_skipped()
        {
            // e.g. A → B → (up via breadcrumb) A: going back from A must land on B, not "A again".
            string cur = Go(@"C:\A", @"C:\B");
            cur = Go(cur, @"C:\A");
            Assert.Equal(@"C:\B", cur = _h.Back(cur));
            Assert.Equal(@"C:\A", cur = _h.Back(cur));
            Assert.Null(_h.Back(cur));
        }

        [Fact]
        public void Same_handles_null()
        {
            Assert.True(NavigationModel.Same(null, null));
            Assert.False(NavigationModel.Same(null, @"C:\A"));
            Assert.False(NavigationModel.Same(@"C:\A", null));
        }

        [Fact]
        public void An_entry_equal_to_the_current_folder_is_skipped()
        {
            _h.Visited(@"C:\A");
            _h.Visited(@"C:\B");
            Assert.Equal(@"C:\A", _h.Back(@"C:\B")); // the top entry is where we are: skip it
        }
    }
}
