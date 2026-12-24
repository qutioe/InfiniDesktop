using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>#84 (Phase 33): chat archive files shown as tiles.</summary>
    [Collection("folder view store")] // FolderViewStore.Computer and LocalDirectory are shared: tests that open folder desktops don't run in parallel
    public sealed class ChatTileTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public ChatTileTests() { Directory.CreateDirectory(_dir); }

        public void Dispose()
        {
            FolderCanvasSource.ShowDotFiles = false;
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        private static string Header(string title = "\"Planning a \\\"Windows\\\" app\"", string gist = "\"Apps \\u0026 websites\"", string url = "https://claude.ai/chat/0a3fd1b1") =>
            "---\n" +
            $"title: {title}\n" +
            "uuid: 0a3fd1b1-d595-4620-a7a6-20a3b1ace158\n" +
            "account: Free\n" +
            $"url: {url}\n" +
            "created: 2026-09-03T02:01:43.445148Z\n" +
            "updated: 2026-09-20T04:15:00.054429Z\n" +
            "messages: 46\n" +
            (gist == null ? "" : $"gist: {gist}\n") +
            "gist_source: prompt\n" +
            "---\n\n## You — 2026-09-02 21:01\n\nHello\n";

        private string Write(string name, string text, bool bom = false)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllText(path, text, new UTF8Encoding(bom));
            return path;
        }

        [Fact]
        public void The_header_gives_title_gist_and_address()
        {
            var chat = ChatFile.For(Write("2026-09-01_Planning a Windows application.md", Header(), bom: true));

            Assert.NotNull(chat);
            Assert.Equal("Planning a \"Windows\" app", chat.Title); // JSON-quoted, unescaped
            Assert.Equal("Apps & websites", chat.Gist);
            Assert.Equal("https://claude.ai/chat/0a3fd1b1", chat.Url);
            Assert.Equal("Free", chat.Account);
            Assert.Equal(46, chat.Messages);
            Assert.Equal(new DateTime(2026, 9, 20, 4, 15, 0, DateTimeKind.Utc), chat.Updated.Value.AddTicks(-(chat.Updated.Value.Ticks % TimeSpan.TicksPerSecond)));
        }

        [Theory]
        [InlineData("# Just notes\n\nNo header here.\n")]                                         // no front matter
        [InlineData("---\ntitle: \"x\"\nurl: https://claude.ai/chat/1\n---\n")]                // no uuid
        [InlineData("---\ntitle: \"x\"\nuuid: 1\nurl: file:///C:/Windows/notepad.exe\n---\n")] // not a web page: never opened
        [InlineData("---\ntitle: \"x\"\nuuid: 1\nurl: https://claude.ai/chat/1\n")]            // never closed
        public void Other_markdown_files_stay_files(string text)
        {
            Assert.Null(ChatFile.For(Write("notes.md", text)));
        }

        [Fact]
        public void Only_markdown_files_are_read()
        {
            Assert.Null(ChatFile.For(Write("chat.txt", Header())));
        }

        [Fact]
        public void A_rewritten_file_is_read_again()
        {
            string path = Write("a.md", Header(gist: "\"first\""));
            Assert.Equal("first", ChatFile.For(path).Gist);
            var same = ChatFile.For(path);
            Assert.Same(same, ChatFile.For(path)); // unchanged: remembered

            File.WriteAllText(path, Header(gist: "\"second, longer\""));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal("second, longer", ChatFile.For(path).Gist);
        }

        [Fact]
        public void The_folder_shows_chats_as_tiles_and_hides_dotfiles()
        {
            Write("2026-09-02_Misc.md", Header(title: "\"Misc\"", gist: "\"Apps and websites\""));
            Write("2026-09-03_No gist.md", Header(title: "\"No gist\"", gist: null));
            Write("readme.md", "# not a chat\n");
            Write(".chatindex.json", "{}");
            Write(".chatsettings.json", "{}");

            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                var byName = scene.Items.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);

                Assert.Equal(new[] { "2026-09-02_Misc.md", "2026-09-03_No gist.md", "readme.md" }, byName.Keys.OrderBy(k => k, StringComparer.Ordinal));
                var misc = byName["2026-09-02_Misc.md"];
                Assert.Equal("Misc", misc.Label);
                Assert.Equal("Apps and websites", misc.Chat.Gist);
                Assert.Equal(CanvasScene.ChatLabelWidth, misc.LabelWidth);
                Assert.True(misc.Bounds.Height >= CanvasScene.LabelHeightRight + CanvasScene.ChatGistHeight); // room for the gist
                Assert.True(byName["2026-09-03_No gist.md"].Bounds.Height < misc.Bounds.Height);
                Assert.Null(byName["readme.md"].Chat);
                Assert.Equal("readme.md", byName["readme.md"].Label);

                // The converter gives it a new title: the tile follows at the next look.
                string path = Path.Combine(_dir, "2026-09-02_Misc.md");
                File.WriteAllText(path, Header(title: "\"Misc, renamed\"", gist: "\"Apps\""));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
                source.Reconcile();
                Assert.Equal("Misc, renamed", misc.Label);
                Assert.Equal("Apps", misc.Chat.Gist);

                // …or it stops being a chat: back to a plain file.
                File.WriteAllText(path, "# plain\n");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
                source.Reconcile();
                Assert.Null(misc.Chat);
                Assert.Equal("2026-09-02_Misc.md", misc.Label);
            }
        }

        [Fact]
        public void Dotfiles_can_be_shown()
        {
            Write(".gitignore", "bin/");
            FolderCanvasSource.ShowDotFiles = true;
            var scene = new CanvasScene();
            using (var source = new FolderCanvasSource(_dir, scene, Dispatcher.CurrentDispatcher))
            {
                source.Start();
                Assert.Contains(scene.Items, i => i.Name == ".gitignore");
                Assert.DoesNotContain(scene.Items, i => i.Name == FolderLayoutStore.FileName); // our own files never
            }
        }
    }
}
