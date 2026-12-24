using System.Collections.Generic;
using System.Linq;
using DocumentViewer;
using InfiniDesktop.Input;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 22: the Document viewer's Markdown reader, styled plugin text, the Text viewer's hand-over, #37.</summary>
    public class DocumentViewerTests
    {
        private static TextBlock Text(Block b) => Assert.IsType<TextBlock>(b);

        [Fact]
        public void Markdown_becomes_headings_paragraphs_lists_code_and_rules()
        {
            var blocks = MarkdownLayout.Build("# Title\n\nSome **bold** and *it* and `code`.\n\n- one\n- two\n\n1. first\n\n```\nx = 1\n```\n\n---\n\n> quoted\n");
            var h = Text(blocks[0]);
            Assert.Equal("Title", h.Text);
            Assert.True(h.Bold && h.Size > MarkdownLayout.BodySize && h.RuleBelow);
            Assert.Equal("title", h.Anchor); // "#title" links go here

            var p = Text(blocks[1]);
            Assert.Equal("Some bold and it and code.", p.Text);
            Assert.Contains(p.Runs, r => r.Bold && p.Text.Substring(r.Start, r.Length) == "bold");
            Assert.Contains(p.Runs, r => r.Italic && p.Text.Substring(r.Start, r.Length) == "it");
            Assert.Contains(p.Runs, r => r.Mono && p.Text.Substring(r.Start, r.Length) == "code");

            Assert.Equal(new[] { "•", "•", "1." }, blocks.OfType<TextBlock>().Where(b => b.Bullet != null).Select(b => b.Bullet));
            Assert.Contains(blocks.OfType<TextBlock>(), b => b.Mono && b.Text == "x = 1" && b.Background != 0);
            Assert.Contains(blocks, b => b is RuleBlock);
            Assert.Contains(blocks.OfType<TextBlock>(), b => b.Text == "quoted" && b.QuoteLevel == 1);
        }

        [Fact]
        public void Links_are_spans_with_their_targets()
        {
            var p = Text(MarkdownLayout.Build("See [the **docs**](https://example.com/d) or <me@example.com>.").Single());
            Assert.Equal("See the docs or me@example.com.", p.Text);
            var docs = p.Links.Single(l => l.Target == "https://example.com/d");
            Assert.Equal("the docs", p.Text.Substring(docs.Start, docs.Length)); // one span, though half of it is bold
            Assert.Contains(p.Links, l => l.Target == "mailto:me@example.com");
            Assert.Contains(p.Runs, r => r.Underline);
        }

        [Fact]
        public void A_table_has_a_header_row_and_cells()
        {
            var t = Assert.IsType<TableBlock>(MarkdownLayout.Build("| A | B |\n|---|--:|\n| 1 | **2** |\n").Single());
            Assert.True(t.HasHeader);
            Assert.Equal(2, t.Rows.Count);
            Assert.Equal("2", t.Rows[1][1].Text);
            Assert.Equal(2, t.Rows[1][1].Align); // right-aligned column
        }

        [Fact]
        public void Plain_text_is_a_line_per_block()
        {
            var blocks = MarkdownLayout.PlainText("a\r\n\tb\n", mono: true);
            Assert.Equal(new[] { "a", "    b", "" }, blocks.Cast<TextBlock>().Select(b => b.Text));
            Assert.All(blocks.Cast<TextBlock>(), b => Assert.True(b.Mono));
        }

        [Fact]
        public void Styled_spans_are_kept_inside_their_text()
        {
            var runs = DisplayListSanitizer.SanitizeRuns(new List<TextRun>
            {
                new TextRun { Start = 2, Length = 100, Bold = true },  // cut at the end
                new TextRun { Start = -1, Length = 3 },                 // dropped
                new TextRun { Start = 9, Length = 1 },                  // past the end: dropped
                new TextRun { Start = 0, Length = 1, FontSize = float.NaN }, // dropped
                null,
            }, textLength: 5);
            var only = Assert.Single(runs);
            Assert.Equal((2, 3), (only.Start, only.Length));
            Assert.Null(DisplayListSanitizer.SanitizeRuns(new List<TextRun> { new TextRun { Start = 0, Length = 1 } }, 0));
        }

        [Fact]
        public void A_saved_Text_viewer_opens_as_the_Document_viewer()
        {
            Assert.Equal("infinidesktop.documentviewer", PluginIdentity.Current("infinidesktop.textviewer"));
            Assert.Equal("infinidesktop.imageviewer", PluginIdentity.Current("infinidesktop.imageviewer"));
            Assert.Equal("remote:1.2.3.4:infinidesktop.textviewer", PluginIdentity.Current("remote:1.2.3.4:infinidesktop.textviewer")); // another computer's may still be the old one
        }

        [Fact]
        public void Alt_drag_draws_a_zone_outside_zone_edit_mode()
        {
            Assert.Equal(CanvasAction.CreateZone, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Alt, PointerTarget.Blank));
            Assert.Equal(CanvasAction.CreateZone, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Alt, PointerTarget.Item));
            Assert.Equal(CanvasAction.Pan, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.None, PointerTarget.Blank));
            Assert.Equal(CanvasAction.RubberBandSelect, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Alt | InputModifiers.Shift, PointerTarget.Blank));
            Assert.Equal(CanvasAction.ZoneClick, InputBindings.GetActionForInput(MouseButton.Left, InputModifiers.Alt, PointerTarget.ZoneChrome));
        }
    }
}
