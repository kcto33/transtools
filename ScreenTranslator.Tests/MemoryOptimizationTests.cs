using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using RapidOcrNet;
using SkiaSharp;

using ScreenTranslator.Services;
using ScreenTranslator.Windows;

using Xunit;
using Xunit.Abstractions;

using DrawingPoint = System.Drawing.Point;
using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Tests;

public sealed class MemoryOptimizationTests(ITestOutputHelper output)
{
  [Fact]
  public void RapidOcrEngineService_CreateLowMemorySessionOptions_DisablesArenaAndMemoryPattern()
  {
    using var options = RapidOcrEngineService.CreateLowMemorySessionOptions(2);

    Assert.False(options.EnableCpuMemArena);
    Assert.False(options.EnableMemoryPattern);
  }

  [Fact]
  public async Task RapidOcrEngineService_AutoUnloadsEngineAfterIdleDelay_AndReloadsLazily()
  {
    var createdCount = 0;
    var disposedCount = 0;
    using var service = new RapidOcrEngineService(
      RapidOcrModelManager.Default,
      idleUnloadDelay: TimeSpan.FromMilliseconds(80),
      sessionFactory: () =>
      {
        Interlocked.Increment(ref createdCount);
        return new FakeRapidOcrSession(() => Interlocked.Increment(ref disposedCount));
      });

    using var bitmap = new Bitmap(32, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);

    var text1 = service.TryRecognize(bitmap);
    Assert.Equal("OCR OK", text1);
    Assert.True(service.IsEngineLoaded);
    Assert.Equal(1, Volatile.Read(ref createdCount));

    // Wait for idle auto-unload timer to dispose the session.
    var deadline = Environment.TickCount64 + 2500;
    while (service.IsEngineLoaded && Environment.TickCount64 < deadline)
    {
      await Task.Delay(25);
    }

    Assert.False(service.IsEngineLoaded);
    Assert.Equal(1, Volatile.Read(ref disposedCount));

    // Subsequent OCR call lazily creates a fresh session.
    var text2 = service.TryRecognize(bitmap);
    Assert.Equal("OCR OK", text2);
    Assert.True(service.IsEngineLoaded);
    Assert.Equal(2, Volatile.Read(ref createdCount));
  }

  [Fact]
  public void CropDesktopRegion_DetachesFromParentFullScreenBitmap_AllowingGcRelease()
  {
    var (cropped, parentRef) = CreateDetachedCropAndWeakParent();

    for (var i = 0; i < 4 && parentRef.IsAlive; i++)
    {
      GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
      GC.WaitForPendingFinalizers();
    }

    Assert.False(parentRef.IsAlive);
    Assert.True(cropped.IsFrozen);
    Assert.Equal(64, cropped.PixelWidth);
    Assert.Equal(48, cropped.PixelHeight);

    var pixel = new byte[4];
    cropped.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
    Assert.Equal(0x33, pixel[0]);
    Assert.Equal(0x66, pixel[1]);
    Assert.Equal(0x99, pixel[2]);
  }

  [Theory]
  [InlineData(1920, 1080, false)]
  [InlineData(2560, 1440, false)]
  [InlineData(3840, 2160, false)]
  [InlineData(5120, 1440, true)]
  [InlineData(7040, 2592, true)]
  [InlineData(3840, 2880, true)]
  public void ScreenMetricsService_ShouldUseActiveMonitorOverlay_MatchesThreshold(int width, int height, bool expected)
  {
    Assert.Equal(expected, ScreenMetricsService.ShouldUseActiveMonitorOverlay(new WinRect(0, 0, width, height)));
  }

  [Fact]
  public void PinWindow_CalculateClampedPixelPosition_StaysWithinSecondaryMonitorBounds()
  {
    // Bottom monitor (DISPLAY3) below 1440p primary
    var bottomWork = new WinRect(0, 1440, 2560, 1400);
    var bottomPos = PinWindow.CalculateClampedPixelPosition(
      new WinRect(400, 1650, 600, 400),
      new System.Drawing.Size(604, 404),
      bottomWork);
    Assert.Equal(new DrawingPoint(400, 1650), bottomPos);

    // Right monitor (DISPLAY5) to the right of 1440p primary
    var rightWork = new WinRect(2560, 0, 1920, 1040);
    var rightPos = PinWindow.CalculateClampedPixelPosition(
      new WinRect(2800, 200, 500, 300),
      new System.Drawing.Size(504, 304),
      rightWork);
    Assert.Equal(new DrawingPoint(2800, 200), rightPos);

    // Left monitor (DISPLAY2) with negative X coordinates
    var leftWork = new WinRect(-2560, 0, 2560, 1400);
    var leftPos = PinWindow.CalculateClampedPixelPosition(
      new WinRect(-1800, 150, 500, 300),
      new System.Drawing.Size(504, 304),
      leftWork);
    Assert.Equal(new DrawingPoint(-1800, 150), leftPos);
  }

  [Fact]
  public void MemoryReclaimService_ReclaimsRepeatedLargeScreenCapturesAndOverlayWindows()
  {
    var bounds = ScreenMetricsService.GetOverlayTargetBoundsPx();
    MemoryReclaimService.ReclaimNow();
    using var proc = Process.GetCurrentProcess();
    proc.Refresh();
    var baselinePrivateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
    var baselineWsMb = proc.WorkingSet64 / (1024.0 * 1024.0);

    var (weakRefs, peakPrivateMb, peakWsMb) = CaptureBatchAndMeasurePeak(bounds, count: 6, proc);

    MemoryReclaimService.ReclaimNow();
    proc.Refresh();
    var afterPrivateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
    var afterWsMb = proc.WorkingSet64 / (1024.0 * 1024.0);

    output.WriteLine(
      $"CaptureBatch ({bounds.Width}x{bounds.Height}) -> Private MB: baseline={baselinePrivateMb:F1}, peak={peakPrivateMb:F1}, afterReclaim={afterPrivateMb:F1}; " +
      $"WorkingSet MB: baseline={baselineWsMb:F1}, peak={peakWsMb:F1}, afterReclaim={afterWsMb:F1}");

    Assert.All(weakRefs, r => Assert.False(r.IsAlive));

    // Simulate three full GPU-hardware screenshot overlay -> crop -> pin cycles on the active monitor.
    WpfTestThread.Run(() =>
    {
      var addedAccent = false;
      if (!System.Windows.Application.Current.Resources.Contains("AccentBrush"))
      {
        System.Windows.Application.Current.Resources["AccentBrush"] = System.Windows.Media.Brushes.DeepSkyBlue;
        addedAccent = true;
      }

      var overlayRefs = new List<WeakReference>();
      var pinWindows = new List<PinWindow>();
      try
      {
        void DrainAndReclaim()
        {
          void PumpIdle()
          {
            var f = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
              System.Windows.Threading.DispatcherPriority.ApplicationIdle,
              new Action(() => f.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(f);
          }

          PumpIdle();
          Thread.Sleep(150);
          PumpIdle();
          MemoryReclaimService.ReclaimNow();
        }

        var cyclePrivateMb = new List<double>();
        var cycleWsMb = new List<double>();
        for (var i = 0; i < 3; i++)
        {
          var sw = Stopwatch.StartNew();
          var (ovRef, pin) = RunOverlayAndPinCycle(bounds);
          sw.Stop();
          overlayRefs.Add(ovRef);
          pinWindows.Add(pin);
          DrainAndReclaim();
          proc.Refresh();
          var currentPrivateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
          var currentWsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
          cyclePrivateMb.Add(currentPrivateMb);
          cycleWsMb.Add(currentWsMb);
          output.WriteLine(
            $"HardwareActiveMonitorCycle[{i}] ({sw.ElapsedMilliseconds} ms) -> Private={currentPrivateMb:F1} MB, WS={currentWsMb:F1} MB, OverlayAlive={ovRef.IsAlive}");
        }

        Assert.All(overlayRefs, r => Assert.False(r.IsAlive));
        // Repeated hardware overlay/pin cycles must plateau rather than leaking per cycle.
        Assert.True(
          cyclePrivateMb[2] - cyclePrivateMb[0] < 150,
          $"Repeated hardware overlay/pin cycles leaked private memory: cycle0={cyclePrivateMb[0]:F1} MB, cycle2={cyclePrivateMb[2]:F1} MB");
      }
      finally
      {
        foreach (var pin in pinWindows)
        {
          pin.Close();
        }

        if (addedAccent)
        {
          System.Windows.Application.Current.Resources.Remove("AccentBrush");
        }
      }
    });

    MemoryReclaimService.ReclaimNow();
    proc.Refresh();
    output.WriteLine(
      $"AfterPinsClosed -> Private MB={proc.PrivateMemorySize64 / (1024.0 * 1024.0):F1}, " +
      $"WorkingSet MB={proc.WorkingSet64 / (1024.0 * 1024.0):F1}");
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static (WeakReference OverlayRef, PinWindow PinWindow) RunOverlayAndPinCycle(WinRect bounds)
  {
    var captured = ScreenCaptureService.CaptureRegion(bounds, [bounds]);
    var overlay = new ScreenshotOverlayWindow(
      new Models.AppSettings(),
      (_, _, _, _) => { },
      onFreeformRequested: null,
      onLongScreenshotRequested: null,
      onGifRecordingRequested: null,
      initialCapturedScreen: captured,
      sharedAccess: null,
      targetBoundsPx: bounds);
    overlay.Show();
    var cropRegion = new WinRect(bounds.Left + 100, bounds.Top + 100, Math.Min(640, bounds.Width - 100), Math.Min(360, bounds.Height - 100));
    var cropped = ScreenshotOverlayWindow.CropDesktopRegion(
      captured,
      bounds.Location,
      cropRegion);
    Assert.NotNull(cropped);
    var pin = new PinWindow();
    pin.SetInitialPixelRegion(cropRegion);
    pin.SetImage(cropped!);
    pin.Show();
    overlay.Close();
    return (new WeakReference(overlay), pin);
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static (List<WeakReference> WeakRefs, double PeakPrivateMb, double PeakWsMb) CaptureBatchAndMeasurePeak(
    WinRect bounds,
    int count,
    Process proc)
  {
    var live = new List<BitmapSource>(count);
    var weakRefs = new List<WeakReference>(count);
    for (var i = 0; i < count; i++)
    {
      var captured = ScreenCaptureService.CaptureRegion(bounds, [bounds]);
      Assert.True(captured.IsFrozen);
      live.Add(captured);
      weakRefs.Add(new WeakReference(captured));
    }

    proc.Refresh();
    var peakPrivateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
    var peakWsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
    GC.KeepAlive(live);
    return (weakRefs, peakPrivateMb, peakWsMb);
  }

  [Fact]
  public void PublishOneFileScript_DisablesSingleFileCompression_ForLowerWorkingSet()
  {
    var script = File.ReadAllText(GetSourceFilePath("scripts", "Publish-OneFile.ps1"));

    Assert.Contains("-p:EnableCompressionInSingleFile=false", script, StringComparison.Ordinal);
    Assert.DoesNotContain("-p:EnableCompressionInSingleFile=true", script, StringComparison.Ordinal);
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static (BitmapSource Cropped, WeakReference ParentRef) CreateDetachedCropAndWeakParent()
  {
    var parent = new WriteableBitmap(2048, 1024, 96, 96, PixelFormats.Bgr32, null);
    var row = new byte[2048 * 4];
    for (var x = 0; x < 2048; x++)
    {
      row[x * 4 + 0] = 0x33;
      row[x * 4 + 1] = 0x66;
      row[x * 4 + 2] = 0x99;
      row[x * 4 + 3] = 0xFF;
    }

    for (var y = 100; y < 148; y++)
    {
      parent.WritePixels(new Int32Rect(0, y, 2048, 1), row, row.Length, 0);
    }

    parent.Freeze();
    var weakRef = new WeakReference(parent);
    var cropped = ScreenshotOverlayWindow.CropDesktopRegion(
      parent,
      new DrawingPoint(0, 0),
      new WinRect(100, 100, 64, 48));

    Assert.NotNull(cropped);
    return (cropped!, weakRef);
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

  private sealed class FakeRapidOcrSession(Action onDispose) : IRapidOcrSession
  {
    public OcrResult Detect(SKBitmap bitmap, RapidOcrOptions options) => new() { TextBlocks = [], StrRes = "OCR OK" };
    public void Dispose() => onDispose();
  }
}
