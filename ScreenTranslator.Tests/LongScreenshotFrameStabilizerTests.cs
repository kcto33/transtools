using System.Drawing;
using System.Drawing.Imaging;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LongScreenshotFrameStabilizerTests
{
  [Fact]
  public async Task CaptureAsync_WaitsForLayoutMotionToStopBeforeReturningAFrame()
  {
    var positions = new Queue<int>([0, 9, 18, 18, 18]);
    var calls = 0;
    using var result = await LongScreenshotFrameStabilizer.CaptureAsync(() =>
    {
      calls++;
      var frame = new Bitmap(300, 240, PixelFormat.Format32bppArgb);
      using var graphics = Graphics.FromImage(frame);
      graphics.Clear(Color.White);
      var offset = positions.Dequeue();
      graphics.FillRectangle(Brushes.Black, 10, 40 + offset, 130, 20);
      graphics.FillRectangle(Brushes.Blue, 30, 140 - offset, 140, 5);
      return frame;
    }, CancellationToken.None);

    Assert.Equal(5, calls);
    Assert.NotNull(result);
    Assert.Equal(Color.Black.ToArgb(), result.GetPixel(10, 58).ToArgb());
  }

  [Fact]
  public async Task CaptureAsync_CanBeCanceledDuringStabilization()
  {
    using var cts = new CancellationTokenSource();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LongScreenshotFrameStabilizer.CaptureAsync(() =>
    {
      cts.Cancel();
      return new Bitmap(20, 20, PixelFormat.Format32bppArgb);
    }, cts.Token));
  }
}
