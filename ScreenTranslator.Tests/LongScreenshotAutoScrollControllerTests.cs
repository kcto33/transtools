using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LongScreenshotAutoScrollControllerTests
{
  [Theory]
  [InlineData(160)]
  [InlineData(240)]
  [InlineData(500)]
  [InlineData(765)]
  public void AutomaticSteps_RetainOverlap_WithMeasuredBrowserScrollSensitivity(int frameHeight)
  {
    // Measured on the real comments page: 120 wheel units move about 368 px.
    const double pixelsPerWheelUnit = 368.0 / 120;
    var controller = new LongScreenshotAutoScrollController(3);
    for (var step = 0; step < 20; step++)
    {
      var wheelDelta = controller.GetWheelDelta(frameHeight);
      var shift = (int)Math.Round(wheelDelta * pixelsPerWheelUnit);
      Assert.InRange(shift, 1, (int)(frameHeight * 0.5));
      controller.ObserveAcceptedScroll(frameHeight, shift);
    }
    var calibratedShift = controller.GetWheelDelta(frameHeight) * pixelsPerWheelUnit;
    Assert.InRange(calibratedShift, frameHeight * 0.33, frameHeight * 0.37);
  }

  [Fact]
  public void AutomaticSteps_RespectTheConfiguredSpeedLimit_AndRestartSmallAfterAReset()
  {
    var controller = new LongScreenshotAutoScrollController(1);
    for (var step = 0; step < 20; step++)
    {
      Assert.InRange(controller.GetWheelDelta(800), 1, 120);
      controller.ObserveAcceptedScroll(800, 1);
    }
    Assert.Equal(120, controller.GetWheelDelta(800));
    controller.Reset();
    Assert.Equal(30, controller.GetWheelDelta(800));
  }

  [Fact]
  public void AutomaticSteps_DoNotJumpAfterAShortMoveNearTheBottom()
  {
    var controller = new LongScreenshotAutoScrollController(12);
    var before = controller.GetWheelDelta(800);
    controller.ObserveAcceptedScroll(800, 1);
    Assert.InRange(controller.GetWheelDelta(800), before, before * 3 / 2);
  }
}
