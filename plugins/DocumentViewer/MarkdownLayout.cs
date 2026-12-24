using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using InfiniDesktop.PluginSdk;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace DocumentViewer
{
    /// <summary>
    /// Markdown (Markdig, with its common extensions: tables, task lists, autolinks, strikethrough, heading ids) turned
    /// into <see cref="Block"/>s: headings, paragraphs, lists, quotes, code, rules and tables, with bold, italic, code and
    /// links styled inside the text. Plain text goes through <see cref="PlainText"/> instead (a line per block).
    /// </summary>
    internal static class MarkdownLayout
    {
        public const double BodySize = 13;
        private const uint LinkColor = 0xFF7FB2FF, CodeColor = 0xFFF0B878, CodePanel = 0xFF10131A, QuoteColor = 0xFFB4BDCC, DimColor = 0xFF8C96A8;
        private static readonly double[] HeadingSizes = { 0, 1.9, 1.55, 1.3, 1.15, 1.05, 1.0 };

        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

        public static List<Block> Build(string markdown)
        {
            var blocks = new List<Block>();
            var doc = Markdown.Parse(markdown ?? "", Pipeline);
            foreach (var b in doc) AddBlock(blocks, b, indent: 0, quote: 0, tight: false);
            if (blocks.Count > 0) blocks[0].SpaceBefore = 0;
            return blocks;
        }

        /// <summary>A plain text file: a block per line, unformatted (monospaced for code and data files).</summary>
        public static List<Block> PlainText(string text, bool mono)
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n');
            return lines.SelectMany(l => Pieces(l)).Select(l => (Block)new TextBlock { Text = l, Size = mono ? 12 : 12.5, Mono = mono }).ToList();
        }

        /// <summary>Very long text in pieces (at line ends where it can): InfiniDesktop draws at most 20,000 characters at once.</summary>
        internal static IEnumerable<string> Pieces(string text, int most = 15000)
        {
            int at = 0;
            while (text.Length - at > most)
            {
                int cut = text.LastIndexOf('\n', at + most - 1, most);
                bool line = cut > at;
                if (!line) cut = at + most - (char.IsHighSurrogate(text[at + most - 1]) ? 1 : 0);
                yield return text.Substring(at, cut - at);
                at = line ? cut + 1 : cut;
            }
            yield return text.Substring(at);
        }

        private static void AddBlock(List<Block> blocks, Markdig.Syntax.Block b, double indent, int quote, bool tight, string bullet = null)
        {
            switch (b)
            {
                case HeadingBlock h:
                {
                    var t = Inlines(h.Inline);
                    int level = Math.Max(1, Math.Min(6, h.Level));
                    blocks.Add(new TextBlock
                    {
                        Text = t.Text, Runs = t.Runs, Links = t.Links, Size = BodySize * HeadingSizes[level], Bold = true, Indent = indent, QuoteLevel = quote,
                        SpaceBefore = level <= 2 ? 18 : 12, RuleBelow = level <= 2, Anchor = h.GetAttributes()?.Id, Color = 0xFFF0F3FA,
                    });
                    break;
                }
                case ParagraphBlock p:
                {
                    var t = Inlines(p.Inline);
                    blocks.Add(new TextBlock
                    {
                        Text = t.Text, Runs = t.Runs, Links = t.Links, Size = BodySize, Indent = indent, Bullet = bullet, QuoteLevel = quote,
                        SpaceBefore = tight ? 3 : 9, Color = quote > 0 ? QuoteColor : 0xFFDDE3EE,
                    });
                    break;
                }
                case ListBlock list:
                {
                    int number = int.TryParse(list.OrderedStart, out int start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        string mark = list.IsOrdered ? number++ + "." : "•";
                        bool first = true;
                        foreach (var child in item)
                        {
                            AddBlock(blocks, child, indent + 22, quote, tight: list.IsLoose == false || !first, bullet: first ? mark : null);
                            first = false;
                        }
                    }
                    break;
                }
                case QuoteBlock q:
                    foreach (var child in q) AddBlock(blocks, child, indent + 16, quote + 1, tight);
                    break;
                case FencedCodeBlock _:
                case CodeBlock _:
                {
                    var leaf = (LeafBlock)b;
                    string code = leaf.Lines.ToString().Replace("\r\n", "\n").Replace("\t", "    ").TrimEnd('\n');
                    double before = 9;
                    foreach (string piece in Pieces(code))
                    {
                        blocks.Add(new TextBlock
                        {
                            Text = piece, Size = 12, Mono = true, Indent = indent, QuoteLevel = quote, SpaceBefore = before,
                            Background = CodePanel, Padding = 8, Color = 0xFFD8DEE9,
                        });
                        before = 0;
                    }
                    break;
                }
                case ThematicBreakBlock _:
                    blocks.Add(new RuleBlock { SpaceBefore = 8 });
                    break;
                case Table table:
                    blocks.Add(TableOf(table, indent));
                    break;
                case LinkReferenceDefinitionGroup _:
                    break; // [name]: url lines aren't shown
                case ContainerBlock container: // anything else that holds blocks (footnotes, custom containers…)
                    foreach (var child in container) AddBlock(blocks, child, indent, quote, tight);
                    break;
                case LeafBlock leaf when leaf.Inline != null:
                {
                    var t = Inlines(leaf.Inline);
                    blocks.Add(new TextBlock { Text = t.Text, Runs = t.Runs, Links = t.Links, Size = BodySize, Indent = indent, QuoteLevel = quote, SpaceBefore = 9 });
                    break;
                }
                case LeafBlock leaf when leaf.Lines.Count > 0:
                    blocks.Add(new TextBlock { Text = leaf.Lines.ToString(), Size = BodySize, Indent = indent, QuoteLevel = quote, SpaceBefore = 9, Color = DimColor });
                    break;
            }
        }

        private static TableBlock TableOf(Table table, double indent)
        {
            var t = new TableBlock { SpaceBefore = 10 };
            foreach (var row in table.OfType<TableRow>())
            {
                if (t.Rows.Count == 0) t.HasHeader = row.IsHeader;
                var cells = new List<TableBlock.Cell>();
                int k = 0;
                foreach (var cell in row.OfType<TableCell>())
                {
                    var paragraphs = cell.OfType<ParagraphBlock>().Select(p => Inlines(p.Inline)).ToList();
                    var joined = paragraphs.Count == 0 ? new StyledText() : paragraphs.Count == 1 ? paragraphs[0] : StyledText.Join(paragraphs);
                    var align = k < table.ColumnDefinitions.Count ? table.ColumnDefinitions[k].Alignment : null;
                    cells.Add(new TableBlock.Cell { Text = joined.Text, Runs = joined.Runs, Links = joined.Links, Align = align == TableColumnAlign.Center ? 1 : align == TableColumnAlign.Right ? 2 : 0 });
                    k++;
                }
                t.Rows.Add(cells);
            }
            return t;
        }

        // ───────────────────────── Inline text ─────────────────────────

        /// <summary>A paragraph's text with its styled spans and links.</summary>
        internal sealed class StyledText
        {
            public string Text = "";
            public List<TextRun> Runs;
            public List<LinkSpan> Links;

            public static StyledText Join(List<StyledText> parts)
            {
                var b = new Builder();
                for (int i = 0; i < parts.Count; i++)
                {
                    if (i > 0) b.Append("\n", default);
                    int offset = b.Length;
                    b.Append(parts[i].Text, default);
                    if (parts[i].Runs != null) foreach (var r in parts[i].Runs) b.Runs.Add(new TextRun { Start = r.Start + offset, Length = r.Length, Bold = r.Bold, Italic = r.Italic, Mono = r.Mono, Underline = r.Underline, Strike = r.Strike, Color = r.Color });
                    if (parts[i].Links != null) foreach (var l in parts[i].Links) b.Links.Add(new LinkSpan { Start = l.Start + offset, Length = l.Length, Target = l.Target });
                }
                return b.Done();
            }
        }

        private struct Style
        {
            public bool Bold, Italic, Mono, Strike;
            public uint Color;
            public string Link;
            public bool Plain => !Bold && !Italic && !Mono && !Strike && Color == 0 && Link == null;
        }

        private sealed class Builder
        {
            private readonly StringBuilder _sb = new StringBuilder();
            public readonly List<TextRun> Runs = new List<TextRun>();
            public readonly List<LinkSpan> Links = new List<LinkSpan>();
            public int Length => _sb.Length;

            public void Append(string text, Style s)
            {
                if (string.IsNullOrEmpty(text)) return;
                int start = _sb.Length;
                _sb.Append(text);
                if (s.Plain) return;
                Runs.Add(new TextRun { Start = start, Length = text.Length, Bold = s.Bold, Italic = s.Italic, Mono = s.Mono, Strike = s.Strike, Underline = s.Link != null, Color = s.Color });
                if (s.Link != null)
                {
                    // One span per link, even when its text is made of several pieces (**bold** inside a link).
                    if (Links.Count > 0 && Links[Links.Count - 1].Target == s.Link && Links[Links.Count - 1].Start + Links[Links.Count - 1].Length == start)
                    {
                        var last = Links[Links.Count - 1];
                        last.Length += text.Length;
                        Links[Links.Count - 1] = last;
                    }
                    else Links.Add(new LinkSpan { Start = start, Length = text.Length, Target = s.Link });
                }
            }

            public StyledText Done() => new StyledText { Text = _sb.ToString(), Runs = Runs.Count == 0 ? null : Runs, Links = Links.Count == 0 ? null : Links };
        }

        private static StyledText Inlines(ContainerInline inline)
        {
            var b = new Builder();
            if (inline != null) Walk(b, inline, default);
            var done = b.Done();
            done.Text = done.Text.TrimEnd('\n');
            return done;
        }

        private static void Walk(Builder b, Inline inline, Style s)
        {
            switch (inline)
            {
                case LiteralInline lit: b.Append(lit.Content.ToString(), s); break;
                case CodeInline code: b.Append(code.Content, new Style { Bold = s.Bold, Italic = s.Italic, Mono = true, Color = s.Link != null ? s.Color : CodeColor, Link = s.Link }); break;
                case LineBreakInline br: b.Append(br.IsHard ? "\n" : " ", s); break;
                case HtmlEntityInline entity: b.Append(entity.Transcoded.ToString(), s); break;
                case HtmlInline html: b.Append(html.Tag, new Style { Mono = true, Color = DimColor, Link = s.Link }); break;
                case TaskList task: b.Append(task.Checked ? "☑ " : "☐ ", s); break;
                case AutolinkInline auto:
                {
                    string url = auto.IsEmail && !auto.Url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? "mailto:" + auto.Url : auto.Url;
                    b.Append(auto.Url, new Style { Bold = s.Bold, Italic = s.Italic, Color = LinkColor, Link = url });
                    break;
                }
                case LinkInline link when link.IsImage:
                {
                    string alt = string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
                    b.Append("[image" + (alt.Length > 0 ? ": " + alt : "") + "]", new Style { Italic = true, Color = DimColor, Link = s.Link });
                    break;
                }
                case LinkInline link:
                {
                    var ls = s;
                    ls.Link = link.GetDynamicUrl?.Invoke() ?? link.Url ?? "";
                    ls.Color = LinkColor;
                    int before = b.Length;
                    foreach (var child in link) Walk(b, child, ls);
                    if (b.Length == before) b.Append(ls.Link, ls); // [](url): show the address
                    break;
                }
                case EmphasisInline em:
                {
                    var es = s;
                    if (em.DelimiterChar == '~') es.Strike = true;
                    else if (em.DelimiterCount >= 2) es.Bold = true;
                    else es.Italic = true;
                    if (em.DelimiterCount >= 3) es.Italic = true;
                    foreach (var child in em) Walk(b, child, es);
                    break;
                }
                case ContainerInline container:
                    foreach (var child in container) Walk(b, child, s);
                    break;
            }
        }
    }
}
