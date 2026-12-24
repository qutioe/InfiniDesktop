using InfiniDesktop.Navigation;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class TransitionTests
    {
        [Fact]
        public void Forward_outgoing_grows_and_fades_quickly_incoming_settles_sharp()
        {
            var t = new DesktopTransition(TransitionKind.Forward);
            Assert.Equal(1, t.OutgoingScale, 6);
            Assert.Equal(1, t.OutgoingOpacity, 6);
            Assert.Equal(DesktopTransition.IncomingStartScaleForward, t.IncomingScale, 6);
            Assert.Equal(1, t.IncomingBlur, 6);

            t.Advance(DesktopTransition.OutgoingDuration / 3);
            Assert.True(t.OutgoingOpacity < 0.35, "fade is front-loaded");
            Assert.True(t.OutgoingScale > 1);

            t.Advance(DesktopTransition.OutgoingDuration);
            Assert.Equal(0, t.OutgoingOpacity, 6); // outgoing is gone well before the incoming finishes
            Assert.False(t.IsDone);

            t.Advance(10);
            Assert.True(t.IsDone);
            Assert.Equal(1, t.IncomingScale, 6);
            Assert.Equal(1, t.IncomingOpacity, 6);
            Assert.Equal(0, t.IncomingBlur, 6);
        }

        [Fact]
        public void Back_is_the_mirror_image()
        {
            var t = new DesktopTransition(TransitionKind.Back);
            t.Advance(0.05);
            Assert.True(t.OutgoingScale < 1, "outgoing recedes");
            Assert.True(t.IncomingScale > 1, "incoming arrives from in front");
        }

        [Fact]
        public void Values_are_monotonic()
        {
            var t = new DesktopTransition(TransitionKind.Forward);
            double lastOpacity = t.IncomingOpacity, lastBlur = t.IncomingBlur;
            for (int i = 0; i < 40; i++)
            {
                t.Advance(1.0 / 60);
                Assert.True(t.IncomingOpacity >= lastOpacity);
                Assert.True(t.IncomingBlur <= lastBlur);
                lastOpacity = t.IncomingOpacity; lastBlur = t.IncomingBlur;
            }
        }
    }
}
