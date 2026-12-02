using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using Screen = System.Windows.Forms.Screen;
using WpfButton = System.Windows.Controls.Button;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace ScreenTranslator.Tests;

public sealed class LookupWindowTests
{
  [Fact]
  public void DistantRegionsAreCroppedSeparatelyFromTheFrozenDesktop()
  {
    byte[] pixels = [11, 22, 33, 44, 55, 66, 77, 88];
    var image = BitmapSource.Create(8, 1, 96, 96, PixelFormats.Gray8, null, pixels, 8);
    image.Freeze();
    var origin = new System.Drawing.Point(-4, 0);

    var left = ScreenshotOverlayWindow.CropDesktopRegion(image, origin, new Rectangle(-5, 0, 3, 1));
    var right = ScreenshotOverlayWindow.CropDesktopRegion(image, origin, new Rectangle(2, 0, 2, 1));

    Assert.NotNull(left);
    Assert.NotNull(right);
    Assert.Equal(2, left.PixelWidth);
    Assert.Equal(2, right.PixelWidth);
    var result = new byte[2];
    left.CopyPixels(result, 2, 0);
    Assert.Equal(new byte[] { 11, 22 }, result);
    right.CopyPixels(result, 2, 0);
    Assert.Equal(new byte[] { 77, 88 }, result);
  }

  [Fact]
  public Task TheUserCanExpandDetailsWithoutIntroducingAnotherWindow() => WithBubbleAsync(bubble =>
  {
    bubble.SetAnswer(new LookupAnswer("一句结论", "展开后显示的细节"));
    var summary = (WpfTextBlock)bubble.FindName("Summary");
    var details = (WpfScrollViewer)bubble.FindName("DetailsPanel");

    Assert.Equal("一句结论", summary.Text);
    Assert.Equal(Visibility.Collapsed, details.Visibility);
    ToggleDetails(bubble);
    Assert.Equal(Visibility.Visible, details.Visibility);
    ToggleDetails(bubble);
    Assert.Equal(Visibility.Collapsed, details.Visibility);
  });

  [Fact]
  public void ClampToWorkingAreaKeepsInBoundsPositionAndClampsOverflow()
  {
    var work = new Rectangle(0, 0, 1920, 1040);

    Assert.Equal(new System.Drawing.Point(500, 400),
      LookupBubbleWindow.ClampToWorkingArea(500, 400, new System.Drawing.Size(320, 90), work));
    Assert.Equal(new System.Drawing.Point(1592, 942),
      LookupBubbleWindow.ClampToWorkingArea(1700, 980, new System.Drawing.Size(320, 90), work));
    Assert.Equal(new System.Drawing.Point(8, 8),
      LookupBubbleWindow.ClampToWorkingArea(-20, -10, new System.Drawing.Size(320, 90), work));
  }

  [Fact]
  public Task ExpandingDetailsKeepsTheBubbleTopLeftAnchoredInsteadOfJumpingUpward() => WithBubbleAsync(bubble =>
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    bubble.SetAnswer(new LookupAnswer("一句结论", "第一行详情\n第二行详情\n第三行详情\n第四行详情"));
    bubble.ShowAt(new Rectangle(work.Left + work.Width / 3, work.Top + work.Height / 3, 16, 16));
    var initial = NativeBounds(bubble);

    ToggleDetails(bubble);
    bubble.UpdateLayout();
    var expanded = NativeBounds(bubble);

    Assert.Equal(initial.Location, expanded.Location);
    Assert.True(expanded.Bottom > initial.Bottom);
  });

  [Fact]
  public Task StreamingTheAnswerNearTheRightEdgeKeepsAllTextInBounds() => WithBubbleAsync(bubble =>
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    bubble.ShowAt(new Rectangle(work.Right - 54, work.Top + work.Height / 2, 16, 16));
    var initial = NativeBounds(bubble);

    bubble.SetAnswer(new LookupAnswer("This streaming answer grows the popup well beyond the width of its waiting indicator."));
    bubble.UpdateLayout();
    var answered = NativeBounds(bubble);

    Assert.True(answered.Width > initial.Width);
    Assert.True(answered.Right <= work.Right - 8);
    Assert.True(answered.Left < initial.Left);
  });

  [Fact]
  public Task ExpandingNearTheBottomEdgeKeepsAllControlsInBounds() => WithBubbleAsync(bubble =>
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    bubble.SetAnswer(new LookupAnswer("一句结论", "第一行详情\n第二行详情\n第三行详情\n第四行详情"));
    bubble.ShowAt(new Rectangle(work.Left + work.Width / 3, work.Bottom - 32, 16, 16));
    var initial = NativeBounds(bubble);

    ToggleDetails(bubble);
    bubble.UpdateLayout();
    var expanded = NativeBounds(bubble);

    Assert.True(expanded.Height > initial.Height);
    Assert.True(expanded.Bottom <= work.Bottom - 8);
    Assert.Equal(initial.Left, expanded.Left);
    Assert.True(expanded.Top < initial.Top);
  });

  private static Rectangle NativeBounds(LookupBubbleWindow bubble)
  {
    var hwnd = new WindowInteropHelper(bubble).Handle;
    Assert.True(NativeMethods.GetWindowRect(hwnd, out var rect));
    return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
  }

  private static void ToggleDetails(LookupBubbleWindow bubble) =>
    ((WpfButton)bubble.FindName("SummaryButton")).RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));

  private static Task WithBubbleAsync(Action<LookupBubbleWindow> check)
  {
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      try
      {
        var bubble = new LookupBubbleWindow(new LookupSettings(), new BubbleSettings());
        try
        {
          check(bubble);
        }
        finally
        {
          bubble.Close();
        }
        complete.SetResult();
      }
      catch (Exception ex)
      {
        complete.SetException(ex);
      }
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
  }
}
