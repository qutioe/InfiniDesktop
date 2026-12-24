using InfiniDesktop.Shell;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 14: menu text.</summary>
    public class MenuTests
    {
        [Fact]
        public void Names_with_an_ampersand_keep_it_in_menus()
        {
            Assert.Equal("R&&D", MenuEntry.Escape("R&D"));
            Assert.Equal("Plain", MenuEntry.Escape("Plain"));
            Assert.Null(MenuEntry.Escape(null));
        }
    }
}
