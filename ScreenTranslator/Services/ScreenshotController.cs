using System.Windows;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;

using WinRect = System.Drawing.Rectangle;
using WpfApplication = System.Windows.Application;
using WpfClipboard = System.Windows.Clipboard;

namespace ScreenTranslator.Services;

internal interface IScreenshotOverlaySessionWindow
{
  event EventHandler Closed;
  void Show();
  bool Focus();
  void Close();
}

internal interface IScreenshotFreeformWindow
{
  event EventHandler Closed;
  void Show();
  bool Focus();
  void Close();
}

internal interface IScreenshotRegionSession : IDisposable
{
  event Action? Closed;
  void Start();
  void Focus();
}

internal interface IScreenshotRecordingSession : IScreenshotRegionSession
{
  bool IsRecording { get; }
  void SetScreenshotInteractionActive(bool active);
}

/// <summary>
/// Manages screenshot flow and pin windows.
/// </summary>
public sealed class ScreenshotController
{
  private readonly AppSettings _settings;
  private readonly SharedAccessService? _sharedAccess;
  private readonly List<Windows.PinWindow> _pinWindows = [];
  private readonly Func<AppSettings, BitmapSource?, Action<BitmapSource, WinRect, double, double>, Action?, Action<WinRect, double, double>?, Action<WinRect, double, double>?, IScreenshotOverlaySessionWindow> _overlayFactory;
  private readonly Func<AppSettings, Action<BitmapSource, WinRect, double, double>, IScreenshotFreeformWindow> _freeformFactory;
  private readonly Func<AppSettings, WinRect, double, double, Action<BitmapSource, WinRect, double, double>, IScreenshotRegionSession> _longScreenshotFactory;
  private readonly Func<AppSettings, WinRect, double, double, Action<BitmapSource, WinRect, double, double>, IScreenshotRegionSession> _gifRecordingFactory;
  private readonly Func<Task<BitmapSource?>> _overlayBackgroundCaptureAsync;
  private WinRect? _lastCapturedOverlayBoundsPx;
  private IReadOnlyList<WinRect>? _lastCapturedWindowRects;
  private IScreenshotOverlaySessionWindow? _overlayWindow;
  private IScreenshotFreeformWindow? _freeformWindow;
  private IScreenshotRegionSession? _longScreenshotSession;
  private IScreenshotRegionSession? _gifRecordingSession;
  private Task? _overlayStartTask;
  private bool _lookupSelectionActive;
  private Action<BitmapSource, WinRect>? _onTranslateImageRequested;
  private Action<BitmapSource, WinRect>? _onLookupImageRequested;
  private Action<string, WinRect>? _onTranslateTextRequested;
  private Action<string, WinRect>? _onLookupTextRequested;

  public ScreenshotController(AppSettings settings)
    : this(settings, sharedAccess: null)
  {
  }

  internal ScreenshotController(AppSettings settings, SharedAccessService? sharedAccess)
  {
    _settings = settings;
    _sharedAccess = sharedAccess;
    _overlayFactory = (appSettings, initialCapturedScreen, onPinRequested, onFreeformRequested, onLongScreenshotRequested, onGifRecordingRequested) =>
      new Windows.ScreenshotOverlayWindow(
        appSettings,
        onPinRequested,
        onFreeformRequested,
        onLongScreenshotRequested,
        onGifRecordingRequested,
        initialCapturedScreen,
        sharedAccess: sharedAccess,
        onOcrTranslateRequested: _onTranslateTextRequested is null ? null : (text, rect) => _onTranslateTextRequested(text, rect),
        onOcrLookupRequested: _onLookupTextRequested is null ? null : (text, rect) => _onLookupTextRequested(text, rect),
        targetBoundsPx: _lastCapturedOverlayBoundsPx,
        onTranslateImageRequested: _onTranslateImageRequested is null ? null : (img, rect) => _onTranslateImageRequested(img, rect),
        detectedWindowRects: _lastCapturedWindowRects);
    _freeformFactory = (appSettings, onPinRequested) =>
    {
      var targetBounds = ScreenMetricsService.GetOverlayTargetBoundsPx();
      return new Windows.FreeformScreenshotWindow(
        appSettings,
        onPinRequested,
        initialCapturedScreen: CaptureOverlayBackground(targetBounds),
        sharedAccess: sharedAccess,
        onOcrTranslateRequested: _onTranslateTextRequested is null ? null : (text, rect) => _onTranslateTextRequested(text, rect),
        onOcrLookupRequested: _onLookupTextRequested is null ? null : (text, rect) => _onLookupTextRequested(text, rect),
        targetBoundsPx: targetBounds);
    };
    _longScreenshotFactory = (appSettings, region, dpiScaleX, dpiScaleY, onPinRequested) =>
      new LongScreenshotSessionCoordinator(appSettings, region, dpiScaleX, dpiScaleY, onPinRequested);
    _gifRecordingFactory = (appSettings, region, dpiScaleX, dpiScaleY, _) =>
      new GifRecordingSessionCoordinator(appSettings, region, dpiScaleX, dpiScaleY);
    _overlayBackgroundCaptureAsync = CaptureInitialOverlayBackgroundAsync;
  }

  internal void SetExternalActions(
    Action<BitmapSource, WinRect>? onTranslateImageRequested,
    Action<BitmapSource, WinRect>? onLookupImageRequested,
    Action<string, WinRect>? onTranslateTextRequested,
    Action<string, WinRect>? onLookupTextRequested)
  {
    _onTranslateImageRequested = onTranslateImageRequested;
    _onLookupImageRequested = onLookupImageRequested;
    _onTranslateTextRequested = onTranslateTextRequested;
    _onLookupTextRequested = onLookupTextRequested;
  }

  internal ScreenshotController(
    AppSettings settings,
    Func<AppSettings, BitmapSource?, Action<BitmapSource, WinRect, double, double>, Action?, Action<WinRect, double, double>?, Action<WinRect, double, double>?, IScreenshotOverlaySessionWindow> overlayFactory,
    Func<AppSettings, Action<BitmapSource, WinRect, double, double>, IScreenshotFreeformWindow> freeformFactory,
    Func<AppSettings, WinRect, double, double, Action<BitmapSource, WinRect, double, double>, IScreenshotRegionSession> longScreenshotFactory,
    Func<AppSettings, WinRect, double, double, Action<BitmapSource, WinRect, double, double>, IScreenshotRegionSession> gifRecordingFactory,
    Func<Task<BitmapSource?>> overlayBackgroundCaptureAsync)
  {
    _settings = settings;
    _overlayFactory = overlayFactory;
    _freeformFactory = freeformFactory;
    _longScreenshotFactory = longScreenshotFactory;
    _gifRecordingFactory = gifRecordingFactory;
    _overlayBackgroundCaptureAsync = overlayBackgroundCaptureAsync;
  }

  /// <summary>
  /// Start the screenshot selection process.
  /// </summary>
  public void StartScreenshot()
  {
    _ = StartScreenshotAsync();
  }

  public Task StartScreenshotAsync()
  {
    if (_lookupSelectionActive)
      return Task.CompletedTask;

    if (_longScreenshotSession is not null)
    {
      _longScreenshotSession.Focus();
      return Task.CompletedTask;
    }

    if (GifRecordingBlocksScreenshot())
    {
      _gifRecordingSession?.Focus();
      return Task.CompletedTask;
    }

    if (_overlayWindow != null)
    {
      _overlayWindow.Focus();
      return Task.CompletedTask;
    }

    if (_freeformWindow != null)
    {
      _freeformWindow.Focus();
      return Task.CompletedTask;
    }

    if (_overlayStartTask is not null && !_overlayStartTask.IsCompleted)
    {
      return _overlayStartTask;
    }

    (_gifRecordingSession as IScreenshotRecordingSession)?.SetScreenshotInteractionActive(true);
    _overlayStartTask = StartScreenshotCoreAsync();
    return _overlayStartTask;
  }

  /// <summary>
  /// Start the freeform screenshot selection process.
  /// </summary>
  public void StartFreeformScreenshot()
  {
    if (_longScreenshotSession is not null)
    {
      _longScreenshotSession.Focus();
      return;
    }

    if (GifRecordingBlocksScreenshot())
    {
      _gifRecordingSession?.Focus();
      return;
    }

    if (_freeformWindow != null)
    {
      _freeformWindow.Focus();
      return;
    }

    CloseOverlayWindowAndFlush();

    _freeformWindow = _freeformFactory(_settings, OnPinRequested);
    _freeformWindow.Closed += (_, _) =>
    {
      _freeformWindow = null;
      UpdateRecordingScreenshotInteraction();
    };
    UpdateRecordingScreenshotInteraction();
    _freeformWindow.Show();
  }

  public void StartLongScreenshot(WinRect region, double dpiScaleX, double dpiScaleY)
  {
    if (_longScreenshotSession is not null)
    {
      _longScreenshotSession.Focus();
      return;
    }

    if (_gifRecordingSession is not null)
    {
      _gifRecordingSession.Focus();
      return;
    }

    CloseOverlayWindowAndFlush();

    _longScreenshotSession = _longScreenshotFactory(
      _settings,
      region,
      dpiScaleX,
      dpiScaleY,
      OnPinRequested);

    _longScreenshotSession.Closed += () =>
    {
      _longScreenshotSession?.Dispose();
      _longScreenshotSession = null;
    };

    _longScreenshotSession.Start();
  }

  public void StartGifRecording(WinRect region, double dpiScaleX, double dpiScaleY)
  {
    if (_gifRecordingSession is not null)
    {
      _gifRecordingSession.Focus();
      return;
    }

    if (_longScreenshotSession is not null)
    {
      _longScreenshotSession.Focus();
      return;
    }

    CloseOverlayWindowAndFlush();

    _gifRecordingSession = _gifRecordingFactory(
      _settings,
      region,
      dpiScaleX,
      dpiScaleY,
      OnPinRequested);

    _gifRecordingSession.Closed += () =>
    {
      _gifRecordingSession?.Dispose();
      _gifRecordingSession = null;
    };

    _gifRecordingSession.Start();
  }

  private void OnPinRequested(BitmapSource image, WinRect region, double dpiScaleX, double dpiScaleY)
  {
    WpfApplication.Current.Dispatcher.Invoke(() =>
    {
      var targetDpi = ScreenMetricsService.GetDpiScaleForBounds(region, dpiScaleX, dpiScaleY);
      var pinWindow = new Windows.PinWindow();
      pinWindow.SetExternalActions(
        _onTranslateImageRequested,
        _onLookupImageRequested,
        (img, ct) => Windows.ScreenshotOverlayWindow.ExtractBestTextFromImageAsync(img, _settings, _sharedAccess, ct));
      pinWindow.SetInitialPixelRegion(region);
      pinWindow.SetImage(image, targetDpi.DpiScaleX, targetDpi.DpiScaleY);

      pinWindow.Closed += (_, _) => _pinWindows.Remove(pinWindow);
      _pinWindows.Add(pinWindow);
      pinWindow.Show();
    });
  }

  public int ClickThroughPinCount => _pinWindows.Count(w => w.IsClickThrough);

  public int RestoreClickThroughPins()
  {
    var restored = 0;
    foreach (var window in _pinWindows.ToList())
    {
      if (window.IsClickThrough)
      {
        window.SetClickThrough(false);
        restored++;
      }
    }

    return restored;
  }

  public (int AffectedCount, bool ClickThroughEnabled) ToggleAllPinClickThrough()
  {
    if (_pinWindows.Count == 0)
    {
      return (0, false);
    }

    var shouldEnable = !ShouldRestoreOnGlobalToggle(_pinWindows.Select(w => w.IsClickThrough));
    var affected = 0;
    foreach (var window in _pinWindows.ToList())
    {
      if (window.IsClickThrough != shouldEnable)
      {
        window.SetClickThrough(shouldEnable);
        affected++;
      }
    }

    return (affected, shouldEnable);
  }

  internal static bool ShouldRestoreOnGlobalToggle(IEnumerable<bool> pinClickThroughStates)
  {
    return pinClickThroughStates.Any(isClickThrough => isClickThrough);
  }

  public bool PinFromClipboard()
  {
    BitmapSource? clipboardImage = null;
    try
    {
      if (WpfClipboard.ContainsImage())
      {
        clipboardImage = WpfClipboard.GetImage();
      }
    }
    catch
    {
      return false;
    }

    if (clipboardImage is null || clipboardImage.PixelWidth <= 0 || clipboardImage.PixelHeight <= 0)
    {
      return false;
    }

    var detached = CreateDetachedBitmapCopy(clipboardImage);
    var cursorPx = NativeMethods.GetCursorPos(out var pt)
      ? new System.Drawing.Point(pt.X, pt.Y)
      : System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea.Location ?? new System.Drawing.Point(100, 100);
    var work = System.Windows.Forms.Screen.FromPoint(cursorPx).WorkingArea;
    var region = CalculateClipboardPinRegion(detached.PixelWidth, detached.PixelHeight, cursorPx, work);
    var dpi = ScreenMetricsService.GetDpiScaleForBounds(region);
    OnPinRequested(detached, region, dpi.DpiScaleX, dpi.DpiScaleY);
    return true;
  }

  internal static WinRect CalculateClipboardPinRegion(
    int pixelWidth,
    int pixelHeight,
    System.Drawing.Point cursorPx,
    WinRect workAreaPx)
  {
    var width = Math.Max(1, pixelWidth);
    var height = Math.Max(1, pixelHeight);
    var maxX = Math.Max(workAreaPx.Left, workAreaPx.Right - Math.Min(width, workAreaPx.Width));
    var maxY = Math.Max(workAreaPx.Top, workAreaPx.Bottom - Math.Min(height, workAreaPx.Height));
    var x = Math.Clamp(cursorPx.X - (width / 2), workAreaPx.Left, maxX);
    var y = Math.Clamp(cursorPx.Y - (height / 2), workAreaPx.Top, maxY);
    return new WinRect(x, y, width, height);
  }

  internal static BitmapSource CreateDetachedBitmapCopy(BitmapSource source)
  {
    var bytesPerPixel = Math.Max(1, (source.Format.BitsPerPixel + 7) / 8);
    var stride = checked(source.PixelWidth * bytesPerPixel);
    var pixels = new byte[checked(stride * source.PixelHeight)];
    source.CopyPixels(pixels, stride, 0);
    var detached = BitmapSource.Create(
      source.PixelWidth,
      source.PixelHeight,
      source.DpiX > 0 ? source.DpiX : 96.0,
      source.DpiY > 0 ? source.DpiY : 96.0,
      source.Format,
      source.Palette,
      pixels,
      stride);
    detached.Freeze();
    return detached;
  }

  /// <summary>
  /// Close all pin windows.
  /// </summary>
  public void CloseAllPinWindows()
  {
    CloseOverlayWindowAndFlush();
    _freeformWindow?.Close();
    _longScreenshotSession?.Dispose();
    _longScreenshotSession = null;
    _gifRecordingSession?.Dispose();
    _gifRecordingSession = null;

    foreach (var window in _pinWindows.ToList())
    {
      window.Close();
    }

    _pinWindows.Clear();
  }

  internal async Task<IReadOnlyList<LookupScreenshot>> SelectLookupRegionsAsync(CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (_lookupSelectionActive || _overlayWindow is not null || _freeformWindow is not null ||
        _longScreenshotSession is not null || _gifRecordingSession is not null || _overlayStartTask is { IsCompleted: false })
      throw new LookupException("Lookup_ScreenshotBusy");

    _lookupSelectionActive = true;
    try
    {
      var snapshot = await _overlayBackgroundCaptureAsync();
      ct.ThrowIfCancellationRequested();
      if (snapshot is null)
        throw new LookupException("Lookup_CaptureFailed");

      var overlay = new Windows.ScreenshotOverlayWindow(
        _settings,
        (_, _, _, _) => { },
        onFreeformRequested: null,
        onLongScreenshotRequested: null,
        onGifRecordingRequested: null,
        initialCapturedScreen: snapshot,
        sharedAccess: _sharedAccess,
        targetBoundsPx: _lastCapturedOverlayBoundsPx);
      return await overlay.SelectForLookupAsync(ct);
    }
    finally
    {
      _lookupSelectionActive = false;
    }
  }

  private async Task StartScreenshotCoreAsync()
  {
    try
    {
      BitmapSource? initialCapturedScreen = null;
      try
      {
        initialCapturedScreen = await _overlayBackgroundCaptureAsync();
      }
      catch
      {
        // Fall back to the overlay's legacy capture path if pre-capture fails.
      }

      if (_longScreenshotSession is not null)
      {
        _longScreenshotSession.Focus();
        return;
      }

      if (GifRecordingBlocksScreenshot())
      {
        _gifRecordingSession?.Focus();
        return;
      }

      if (_overlayWindow != null)
      {
        _overlayWindow.Focus();
        return;
      }

      if (_freeformWindow != null)
      {
        _freeformWindow.Focus();
        return;
      }

      _overlayWindow = _overlayFactory(
        _settings,
        initialCapturedScreen,
        OnPinRequested,
        StartFreeformScreenshot,
        _gifRecordingSession is null ? StartLongScreenshot : null,
        _gifRecordingSession is null ? StartGifRecording : null);
      _overlayWindow.Closed += (_, _) =>
      {
        _overlayWindow = null;
        UpdateRecordingScreenshotInteraction();
      };
      _overlayWindow.Show();
    }
    finally
    {
      _overlayStartTask = null;
      UpdateRecordingScreenshotInteraction();
    }
  }

  private void CloseOverlayWindowAndFlush()
  {
    if (_overlayWindow is null)
    {
      return;
    }

    _overlayWindow.Close();
    try
    {
      _ = NativeMethods.DwmFlush();
    }
    catch
    {
      // Best-effort sync so the cloaked overlay is gone from DWM before the next capture begins.
    }
  }

  private bool GifRecordingBlocksScreenshot()
  {
    return _gifRecordingSession is not null && _gifRecordingSession is not IScreenshotRecordingSession { IsRecording: true };
  }

  private void UpdateRecordingScreenshotInteraction()
  {
    (_gifRecordingSession as IScreenshotRecordingSession)?.SetScreenshotInteractionActive(
      _overlayWindow is not null || _freeformWindow is not null || _overlayStartTask is { IsCompleted: false });
  }

  private Task<BitmapSource?> CaptureInitialOverlayBackgroundAsync()
  {
    var targetBounds = ScreenMetricsService.GetOverlayTargetBoundsPx();
    _lastCapturedOverlayBoundsPx = targetBounds;
    _lastCapturedWindowRects = WindowBoundsDetector.CaptureVisibleWindowRects(targetBounds);
    return Task.Run(() => (BitmapSource?)CaptureOverlayBackground(targetBounds));
  }

  internal static Task WarmUpCaptureAsync(CancellationToken ct)
  {
    return Task.Run(() =>
    {
      ct.ThrowIfCancellationRequested();
      var bounds = ScreenMetricsService.GetOverlayTargetBoundsPx();
      _ = CaptureOverlayBackground(new WinRect(bounds.Left, bounds.Top, 1, 1));
    }, ct);
  }

  private static BitmapSource CaptureOverlayBackground(WinRect bounds)
  {
    return ScreenCaptureService.CaptureRegion(bounds);
  }
}
