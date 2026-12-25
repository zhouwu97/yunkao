using YunKao.Core.Presentation;

namespace YunKao.Tests;

public sealed class LiquidPressBounceTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(144)]
    public void PressSwellsQuicklyAndReleaseReboundsOnceBeforeSettling(int fps)
    {
        var bounce = new LiquidPressBounce();
        bounce.Press();
        for (int i = 0; i < fps * .2; i++) bounce.Advance(1d / fps);
        Assert.InRange(bounce.Value, .95, 1.05);
        for (int i = 0; i < fps; i++) bounce.Advance(1d / fps);
        Assert.Equal(1, bounce.Value); Assert.False(bounce.Moving);

        bounce.Release();
        double lowest = 1;
        for (int i = 0; i < fps; i++) { bounce.Advance(1d / fps); lowest = Math.Min(lowest, bounce.Value); }
        Assert.InRange(lowest, -.1, -.005);
        Assert.Equal(0, bounce.Value); Assert.False(bounce.Moving);
    }

    [Fact]
    public void GrowthIsCappedForWideBarsAndLargerForRoundButtons()
    {
        Assert.Equal(.04, LiquidPressBounce.Growth(214));
        Assert.Equal(18d / 660, LiquidPressBounce.Growth(660));
        Assert.Equal(.08, LiquidPressBounce.Growth(40, round: true));
        Assert.Equal(0, LiquidPressBounce.Growth(0));
    }

    [Fact]
    public void FirmButtonsUseTheSameBounceAndReturnToRest()
    {
        var motion = new LiquidSurfaceMotion(3, .5, .18, firm: true) { Growth = .08 };
        motion.Press(0, 0, 40, 40);
        for (int i = 0; i < 120; i++) motion.Advance(1d / 120);
        Assert.Equal(1.08, motion.Lift, 3);
        motion.Release();
        for (int i = 0; i < 240 && motion.Moving; i++) motion.Advance(1d / 120);
        Assert.False(motion.Moving);
        Assert.Equal(1, motion.Lift);
    }
}
