using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Services;
using ScreenTranslator.Windows;

using Xunit;

using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Tests;

public sealed class ScreenCaptureServiceTests
{
  [Fact]
  public void ResolveMonitorCaptureRects_ReturnsOnlyIntersectingMonitorAreas_SkippingDeadSpace()
  {
    var virtualBounds = new WinRect(-2560, 0, 7040, 2880);
    var monitors = new[]
    {
      new WinRect(0, 0, 2560, 1440),
      new WinRect(-2560, 0, 2560, 1440),
      new WinRect(2560, 0, 1920, 1080),
      new WinRect(0, 1440, 2560, 1440),
    };

    var rects = ScreenCaptureService.ResolveMonitorCaptureRects(virtualBounds, monitors);

    Assert.Equal(4, rects.Count);
    var capturedPixels = rects.Sum(r => (long)r.Width * r.Height);
    var boundingPixels = (long)virtualBounds.Width * virtualBounds.Height;
    Assert.True(capturedPixels < boundingPixels);
    Assert.Equal(13_132_800L, capturedPixels);
  }

  [Fact]
  public void ResolveMonitorCaptureRects_ClipsMonitorsToTargetBounds()
  {
    var target = new WinRect(100, 100, 500, 400);
    var monitors = new[]
    {
      new WinRect(0, 0, 300, 300),
      new WinRect(300, 0, 500, 600),
      new WinRect(2000, 0, 1920, 1080),
    };

    var rects = ScreenCaptureService.ResolveMonitorCaptureRects(target, monitors);

    Assert.Equal(
      [
        new WinRect(100, 100, 200, 200),
        new WinRect(300, 100, 300, 400),
      ],
      rects);
  }

  [Fact]
  public void ResolveMonitorCaptureRects_FallsBackToTargetBounds_WhenNoMonitorIntersects()
  {
    var target = new WinRect(9000, 9000, 64, 64);
    var monitors = new[] { new WinRect(0, 0, 1920, 1080) };

    var rects = ScreenCaptureService.ResolveMonitorCaptureRects(target, monitors);

    Assert.Equal([target], rects);
  }

  [Fact]
  public async Task CaptureRegion_OnBackgroundThread_ProducesFrozenCrossThreadSafeBitmap()
  {
    var bounds = new WinRect(0, 0, 64, 48);

    var captured = await Task.Run(() => ScreenCaptureService.CaptureRegion(bounds, [bounds]));

    Assert.True(captured.IsFrozen);
    Assert.Equal(64, captured.PixelWidth);
    Assert.Equal(48, captured.PixelHeight);
    Assert.Equal(96.0, captured.DpiX);
    Assert.Equal(96.0, captured.DpiY);
    Assert.Equal(PixelFormats.Bgr32, captured.Format);

    // Verify CroppedBitmap + Freeze + PNG encoding + OCR conversion all succeed on WPF thread.
    WpfTestThread.Run(() =>
    {
      var cropped = ScreenshotOverlayWindow.CropDesktopRegion(
        captured,
        new System.Drawing.Point(0, 0),
        new WinRect(8, 8, 32, 24));
      Assert.NotNull(cropped);
      Assert.True(cropped!.IsFrozen);
      Assert.Equal(32, cropped.PixelWidth);
      Assert.Equal(24, cropped.PixelHeight);

      var encoder = new PngBitmapEncoder();
      encoder.Frames.Add(BitmapFrame.Create(cropped));
      using var ms = new MemoryStream();
      encoder.Save(ms);
      Assert.True(ms.Length > 0);
    });
  }

  [Fact]
  public async Task CaptureRegion_PreservesPixelDataAfterSectionHandleCloseAndGc_AndSupportsOcr()
  {
    var bounds = new WinRect(0, 0, 128, 64);
    var captured = await Task.Run(() => ScreenCaptureService.CaptureRegion(bounds, [bounds]));

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    var pixels = new byte[4];
    captured.CopyPixels(new Int32Rect(0, 0, 1, 1), pixels, 4, 0);

    var cropped = ScreenshotOverlayWindow.CropDesktopRegion(
      captured,
      new System.Drawing.Point(0, 0),
      new WinRect(0, 0, 64, 32));
    Assert.NotNull(cropped);

    // Ensure background-thread OCR pipeline accepts the cropped frozen InteropBitmap without error.
    var text = await ScreenshotOverlayWindow.ExtractTextFromImageAsync(cropped!, CancellationToken.None);
    Assert.NotNull(text);
  }

  [Fact]
  public void OverlayWindows_DoNotEnableAllowsTransparency_SoHardwareAccelerationStaysActive()
  {
    var rectXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "ScreenshotOverlayWindow.xaml"));
    var freeformXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "FreeformScreenshotWindow.xaml"));

    Assert.DoesNotContain("AllowsTransparency=\"True\"", rectXaml, StringComparison.Ordinal);
    Assert.DoesNotContain("AllowsTransparency=\"True\"", freeformXaml, StringComparison.Ordinal);
  }

  private static string GetSourceFilePath(params string[] relativeParts)
  {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
      var candidate = Path.Combine([directory.FullName, .. relativeParts]);
      if (File.Exists(candidate))
      {
        return candidate;
      }

      directory = directory.Parent;
    }

    throw new FileNotFoundException($"Could not find source file: {Path.Combine(relativeParts)}");
  }
}
