using System.Drawing;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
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
  public async Task TheUserCanExpandDetailsWithoutIntroducingAnotherWindow()
  {
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      try
      {
        var bubble = new LookupBubbleWindow(new LookupSettings(), new BubbleSettings());
        try
        {
          bubble.SetAnswer(new LookupAnswer("一句结论", "展开后显示的细节"));
          var summary = (WpfTextBlock)bubble.FindName("Summary");
          var button = (WpfButton)bubble.FindName("SummaryButton");
          var details = (WpfScrollViewer)bubble.FindName("DetailsPanel");

          Assert.Equal("一句结论", summary.Text);
          Assert.Equal(Visibility.Collapsed, details.Visibility);
          button.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
          Assert.Equal(Visibility.Visible, details.Visibility);
          button.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
          Assert.Equal(Visibility.Collapsed, details.Visibility);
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
    await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
  }
}
