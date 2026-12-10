using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ScreenTranslator.Models;
using ScreenTranslator.Windows;
using Screen = System.Windows.Forms.Screen;
using WpfClipboard = System.Windows.Clipboard;
using WpfTextDataFormat = System.Windows.TextDataFormat;

namespace ScreenTranslator.Services;

internal static class StartupWarmupService
{
  internal static async Task RunAsync(Dispatcher dispatcher, AppSettings settings, CancellationToken ct)
  {
    var captureWarmup = TryWarmUpAsync(() => ScreenshotController.WarmUpCaptureAsync(ct));
    var clipboardWarmup = TryWarmUpAsync(() => ClipboardThread.InvokeAsync(
      () => WpfClipboard.ContainsText(WpfTextDataFormat.UnicodeText), ct));

    // Separate idle operations let input run between the two window warmups.
    await TryWarmUpAsync(() => dispatcher.InvokeAsync(
      () => WarmUpWindow(new OverlayWindow(Screen.PrimaryScreen ?? Screen.AllScreens[0])),
      DispatcherPriority.ApplicationIdle, ct).Task);
    await TryWarmUpAsync(() => dispatcher.InvokeAsync(
      () => WarmUpWindow(new ScreenshotOverlayWindow(settings, (_, _, _, _) => { })),
      DispatcherPriority.ApplicationIdle, ct).Task);

    await Task.WhenAll(captureWarmup, clipboardWarmup);
    MemoryReclaimService.ScheduleReclaim(600);
  }

  internal static void WarmUpWindow(Window window)
  {
    try
    {
      window.ShowActivated = false;
      new WindowInteropHelper(window).EnsureHandle();
      var bounds = ScreenMetricsService.GetOverlayTargetBoundsPx();
      var dpi = ScreenMetricsService.GetDpiScale(window);
      var size = new System.Windows.Size(bounds.Width / dpi.DpiScaleX, bounds.Height / dpi.DpiScaleY);
      window.Width = size.Width;
      window.Height = size.Height;

      // A hidden Window skips layout; measure its content explicitly to load
      // templates and fonts without showing a mask or taking keyboard focus.
      if (window.Content is UIElement content)
      {
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();
      }
    }
    finally
    {
      window.Close();
    }
  }

  private static async Task TryWarmUpAsync(Func<Task> warmUpAsync)
  {
    try
    {
      await warmUpAsync();
    }
    catch (OperationCanceledException)
    {
      // The app may exit before its idle work runs.
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Startup warmup skipped: {ex.Message}");
    }
  }
}
