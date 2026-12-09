using System.Drawing;
using ScreenTranslator.Interop;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LongScreenshotScrollInputTests
{
  [Theory]
  [InlineData(200, 185, 1064, 765, 30)]
  [InlineData(-1500, -800, 500, 600, 85)]
  public void Scroll_SendsWheelToTheSelectedWindow_UsingSignedScreenCoordinates(int x, int y, int width, int height, int delta)
  {
    var points = new List<Point>();
    var messages = new List<(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam)>();
    var target = new LongScreenshotScrollInput.Target(new IntPtr(12), new IntPtr(10), 99);
    var input = new LongScreenshotScrollInput(point => { points.Add(point); return target; },
      (window, message, wParam, lParam) => { messages.Add((window, message, wParam, lParam)); return true; });
    var region = new Rectangle(x, y, width, height);
    input.Bind(region);
    Assert.True(input.TryScroll(region, delta));
    Assert.True(input.TryScroll(region, delta));

    var center = new Point(x + width / 2, y + height / 2);
    Assert.All(points, point => Assert.Equal(center, point));
    Assert.Equal(2, messages.Count);
    Assert.All(messages, message =>
    {
      Assert.Equal(target.Window, message.Window);
      Assert.Equal(NativeMethods.WM_MOUSEWHEEL, message.Message);
      Assert.Equal(-delta, unchecked((short)(message.WParam.ToInt64() >> 16)));
      Assert.Equal(0, message.WParam.ToInt64() & 0xFFFF);
      Assert.Equal(center.X, unchecked((short)message.LParam.ToInt64()));
      Assert.Equal(center.Y, unchecked((short)(message.LParam.ToInt64() >> 16)));
    });
  }

  [Theory]
  [InlineData(11, 99)]
  [InlineData(10, 100)]
  public void Scroll_DoesNotSwitchToAnotherWindowOrAReusedHandle(int root, uint processId)
  {
    LongScreenshotScrollInput.Target? target = new(new IntPtr(12), new IntPtr(10), 99);
    var posted = false;
    var input = new LongScreenshotScrollInput(_ => target, (_, _, _, _) => posted = true);
    var region = new Rectangle(0, 0, 600, 400);
    input.Bind(region);
    target = new(new IntPtr(13), new IntPtr(root), processId);
    Assert.False(input.TryScroll(region, 30));
    Assert.False(posted);
  }

  [Fact]
  public void Scroll_AllowsARecreatedChildInsideTheSameOriginalWindow()
  {
    var target = new LongScreenshotScrollInput.Target(new IntPtr(12), new IntPtr(10), 99);
    var window = IntPtr.Zero;
    var input = new LongScreenshotScrollInput(_ => target, (handle, _, _, _) => { window = handle; return true; });
    var region = new Rectangle(0, 0, 600, 400);
    input.Bind(region);
    target = target with { Window = new IntPtr(14) };
    Assert.True(input.TryScroll(region, 30));
    Assert.Equal(new IntPtr(14), window);
  }

  [Fact]
  public void Scroll_ReportsMessageRejection_InsteadOfFallingBackToPhysicalMouseInput()
  {
    var input = new LongScreenshotScrollInput(_ => new(new IntPtr(12), new IntPtr(10), 99), (_, _, _, _) => false);
    Assert.False(input.TryScroll(new Rectangle(0, 0, 600, 400), 30));
  }

  [Fact]
  public void Scroll_DoesNotSendAnUntargetedMessage_WhenTheWindowIsMissing()
  {
    var posted = false;
    var input = new LongScreenshotScrollInput(_ => null, (_, _, _, _) => posted = true);
    Assert.False(input.TryScroll(new Rectangle(0, 0, 600, 400), 30));
    Assert.False(posted);
  }
}
