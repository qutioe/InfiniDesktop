using System;
using System.IO.MemoryMappedFiles;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 25 (#54): shared-memory pictures, as the host reads them.</summary>
    public class SharedPictureTests
    {
        private static MemoryMappedFile Make(string name, int w, int h, int magic = 0x50534449, long sequence = 0)
        {
            var map = MemoryMappedFile.CreateNew(name, 64 + (long)w * 4 * h);
            using (var v = map.CreateViewAccessor())
            {
                v.Write(0, magic); v.Write(4, 1); v.Write(8, w); v.Write(12, h); v.Write(16, w * 4); v.Write(24, sequence);
                v.Write(64, (byte)10); v.Write(65, (byte)20); v.Write(66, (byte)30); v.Write(67, (byte)255); // the first pixel
            }
            return map;
        }

        private static string NewName() => SharedPictureView.NamePrefix + "test." + Guid.NewGuid().ToString("N");

        [Fact]
        public void A_shared_picture_opens_only_with_its_name_header_and_size_matching()
        {
            string name = NewName();
            using (Make(name, 8, 4))
            {
                using (var view = SharedPictureView.Open(name, 8, 4, out string error))
                {
                    Assert.NotNull(view);
                    Assert.Null(error);
                    var px = view.Snapshot();
                    Assert.Equal((8, 4), (px.Width, px.Height));
                    Assert.Equal(new byte[] { 10, 20, 30, 255 }, new[] { px.Bgra[0], px.Bgra[1], px.Bgra[2], px.Bgra[3] });
                }
                Assert.Null(SharedPictureView.Open(name, 9, 4, out _));                        // not the size it says
                Assert.Null(SharedPictureView.Open(@"Local\Something.Else", 8, 4, out var e)); // not one of ours
                Assert.Contains("name", e);
            }
            string bad = NewName();
            using (Make(bad, 8, 4, magic: 1234)) Assert.Null(SharedPictureView.Open(bad, 8, 4, out _)); // not a picture header
        }

        [Fact]
        public void Changes_add_up_to_one_rectangle_and_too_many_mean_everything()
        {
            string name = NewName();
            using (Make(name, 100, 50))
            using (var view = SharedPictureView.Open(name, 100, 50, out _))
            {
                Assert.Equal((0, 0, 100, 50), view.DirtySince(0)); // never copied: all of it
                view.Changed(0, 0, 1, 1);    // version 1: the first copy covers up to here
                view.Changed(10, 10, 5, 5);
                long seen = view.Version;
                view.Changed(20, 5, 10, 10);
                view.Changed(90, 40, 50, 50); // clipped to the picture
                Assert.Equal((10, 5, 90, 45), view.DirtySince(seen - 1));
                Assert.Equal((20, 5, 80, 45), view.DirtySince(seen));
                for (int i = 0; i < 40; i++) view.Changed(1, 1, 1, 1);
                Assert.Equal((0, 0, 100, 50), view.DirtySince(seen)); // longer ago than it remembers
            }
        }

        [Fact]
        public void A_picture_being_written_is_not_copied_for_the_map()
        {
            string name = NewName();
            using (Make(name, 4, 4, sequence: 3)) // odd: the plugin is writing
            using (var view = SharedPictureView.Open(name, 4, 4, out _))
                Assert.Null(view.Snapshot());
        }

        [Fact]
        public void Shared_texture_handles_are_read_from_their_text()
        {
            Assert.Equal(new[] { new IntPtr(1234), new IntPtr(5678) }, SharedTextureInfo.ParseHandles("1234;5678"));
            Assert.Null(SharedTextureInfo.ParseHandles("1234"));
            Assert.Null(SharedTextureInfo.ParseHandles("0;5"));
            Assert.Null(SharedTextureInfo.ParseHandles("x;5"));
        }
    }
}
