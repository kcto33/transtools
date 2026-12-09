using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;

using WinRect = System.Drawing.Rectangle;
using WpfScaleTransform = System.Windows.Media.ScaleTransform;
using GrayFrame = ScreenTranslator.Services.LongScreenshotFrameMatcher.Frame;

namespace ScreenTranslator.Services;

public enum LongScreenshotRunState
{
  Running,
  Paused,
  PendingFix,
  Completed,
  Canceled,
}

public enum LongScreenshotMarkerStatus
{
  Matched,
  Failed,
  ManuallyResolved,
  Skipped,
}

public enum LongScreenshotStopReason
{
  CompletedByUser,
  AutoReachedBottom,
  MaxFramesReached,
  MaxHeightReached,
  TooManySkippedFrames,
  NoFrames,
  Canceled,
  Error,
}

public sealed record LongScreenshotMarker(int Index, LongScreenshotMarkerStatus Status, double OutputRatioY, double MadPercent);

public sealed class LongScreenshotProgress
{
  public int CapturedFrames { get; init; }
  public int AcceptedFrames { get; init; }
  public int TotalHeightPx { get; init; }
  public int ConsecutiveNoChange { get; init; }
  public int ConsecutiveSkips { get; init; }
  public double LastMadPercent { get; init; }
  public string StatusKey { get; init; } = "LongScreenshot_Status_Ready";
  public BitmapSource? CurrentFramePreview { get; init; }
  public BitmapSource? StitchedPreview { get; init; }
  public IReadOnlyList<LongScreenshotMarker> Markers { get; init; } = [];
  public bool HasPendingMismatch { get; init; }
  public bool IsAutoScrolling { get; init; }
  public LongScreenshotRunState RunState { get; init; } = LongScreenshotRunState.Paused;
}

public sealed class LongScreenshotResult
{
  public BitmapSource? Image { get; init; }
  public int CapturedFrames { get; init; }
  public int AcceptedFrames { get; init; }
  public int TotalHeightPx { get; init; }
  public LongScreenshotStopReason StopReason { get; init; }
  public IReadOnlyList<LongScreenshotMarker> Markers { get; init; } = [];
}

public sealed class LongScreenshotService
{
  public LongScreenshotSession CreateSession(WinRect region, LongScreenshotSettings settings)
  {
    return new LongScreenshotSession(region, settings);
  }
}

public sealed class LongScreenshotSession : IDisposable
{
  private const int MinOverlapPx = 32;
  private const double MinOverlapRatio = 0.2;
  // Allow very high overlap to support small manual scroll steps.
  // A lower ceiling (e.g. 85%) can force duplicated content seams.
  private const double MaxOverlapRatio = 1.0;

  private readonly object _syncRoot = new();
  private readonly LongScreenshotSettings _rawSettings;
  private readonly LongScreenshotAutoScrollController _autoScrollController;
  private readonly LongScreenshotScrollInput _scrollInput = new();
  private readonly CancellationTokenSource _cts = new();
  private readonly List<Bitmap> _segments = [];
  private readonly List<LongScreenshotMarker> _markers = [];

  private Task? _loopTask;
  private WinRect _region;

  private bool _stopRequested;
  private bool _canceled;
  private bool _disposed;

  private int _capturedFrames;
  private int _acceptedFrames;
  private int _totalHeight;
  private int _noChangeCount;
  private int _skipCount;
  private double _lastMad;
  private long _noChangeStartedAt;
  private int _fixedLeftPx;
  private int _fixedRightPx;

  private long _scrollAttempts;
  private long _processedScrollAttempts;
  private long _lastScrollAttemptAt;

  private GrayFrame? _previousAcceptedGray;
  private GrayFrame? _previousCapturedGray;
  private bool _autoScrollEnabled;
  private int _autoMismatchRetries;

  private Bitmap? _pendingFrame;
  private GrayFrame? _pendingGray;
  private double _pendingMad;

  private LongScreenshotResult? _result;

  public event Action<LongScreenshotProgress>? ProgressChanged;
  public event Action<LongScreenshotResult>? Completed;

  /// <summary>
  /// Called synchronously before each screen capture so callers can hide
  /// overlay windows that would otherwise pollute the captured frame.
  /// </summary>
  public Action? BeforeCapture { get; set; }

  /// <summary>
  /// Called synchronously after each screen capture to restore any overlays
  /// hidden by <see cref="BeforeCapture"/>.
  /// </summary>
  public Action? AfterCapture { get; set; }

  // Diagnostics copy frames here before they are stitched; no screen data is
  // retained or exported unless a local diagnostic subscriber is attached.
  internal Action<Bitmap>? CapturedFrameObserver { get; set; }

  public LongScreenshotSession(WinRect region, LongScreenshotSettings settings)
  {
    _region = region;
    _rawSettings = settings ?? new LongScreenshotSettings();
    _autoScrollController = new LongScreenshotAutoScrollController(_rawSettings.WheelNotchesPerStep);
    RunState = LongScreenshotRunState.Paused;
  }

  public LongScreenshotRunState RunState { get; private set; }

  public void Start()
  {
    lock (_syncRoot)
    {
      if (_loopTask is not null)
      {
        return;
      }

      RunState = LongScreenshotRunState.Running;
      _loopTask = Task.Run(() => CaptureLoopAsync(_cts.Token));
    }
  }

  public void Pause()
  {
    lock (_syncRoot)
    {
      if (RunState == LongScreenshotRunState.Running)
      {
        _autoScrollEnabled = false;
        RunState = LongScreenshotRunState.Paused;
        RaiseProgressLocked("LongScreenshot_Status_Paused", null);
      }
    }
  }

  public void Resume()
  {
    lock (_syncRoot)
    {
      if (RunState == LongScreenshotRunState.Paused)
      {
        RunState = LongScreenshotRunState.Running;
        RaiseProgressLocked("LongScreenshot_Status_Running", null);
      }
    }
  }

  public void Stop()
  {
    lock (_syncRoot)
    {
      _stopRequested = true;
      _autoScrollEnabled = false;
    }
  }

  public void Cancel()
  {
    lock (_syncRoot)
    {
      _canceled = true;
      _autoScrollEnabled = false;
      RunState = LongScreenshotRunState.Canceled;
    }

    _cts.Cancel();
  }

  public void NotifyScrollAttempt()
  {
    Volatile.Write(ref _lastScrollAttemptAt, Environment.TickCount64);
    Interlocked.Increment(ref _scrollAttempts);
  }

  public void UpdateRegion(WinRect region)
  {
    lock (_syncRoot)
    {
      if (_region != region)
      {
        _fixedLeftPx = 0;
        _fixedRightPx = 0;
        _autoScrollController.Reset();
        _autoMismatchRetries = 0;
      }
      _region = region;
    }
  }

  public void SetAutoScroll(bool enabled)
  {
    lock (_syncRoot)
    {
      if (enabled != _autoScrollEnabled)
      {
        _autoScrollController.Reset();
        _autoMismatchRetries = 0;
      }
      _autoScrollEnabled = enabled;
    }
  }

  public bool TryResolvePendingMismatch(double ratioY)
  {
    lock (_syncRoot)
    {
      if (RunState != LongScreenshotRunState.PendingFix || _pendingFrame is null || _pendingGray is null)
      {
        return false;
      }

      var pending = _pendingFrame;
      var pendingGray = _pendingGray;
      var overlap = CalculateManualOverlap(pending.Height, ratioY);
      if (!TryAppendFrameLocked(pending, pendingGray, overlap, LongScreenshotMarkerStatus.ManuallyResolved, _pendingMad))
      {
        return false;
      }

      _pendingFrame = null;
      _pendingGray = null;
      _pendingMad = 0;
      _skipCount = 0;
      _autoMismatchRetries = 0;
      RunState = LongScreenshotRunState.Running;
      RaiseProgressLocked("LongScreenshot_Status_ManualResolved", pending);
      return true;
    }
  }

  public bool SkipPendingMismatch()
  {
    lock (_syncRoot)
    {
      if (RunState != LongScreenshotRunState.PendingFix || _pendingFrame is null)
      {
        return false;
      }

      AddMarkerLocked(LongScreenshotMarkerStatus.Skipped, _pendingMad);
      _pendingFrame.Dispose();
      _pendingFrame = null;
      _pendingGray = null;
      _pendingMad = 0;
      _autoMismatchRetries = 0;
      RunState = LongScreenshotRunState.Running;
      RaiseProgressLocked("LongScreenshot_Status_FrameSkipped", null);
      return true;
    }
  }

  public LongScreenshotResult? GetResult()
  {
    lock (_syncRoot)
    {
      return _result;
    }
  }

  public void Dispose()
  {
    if (_disposed)
    {
      return;
    }

    _disposed = true;
    _cts.Cancel();

    try
    {
      _loopTask?.Wait(500);
    }
    catch
    {
      // ignore
    }

    _cts.Dispose();

    lock (_syncRoot)
    {
      foreach (var segment in _segments)
      {
        segment.Dispose();
      }

      _segments.Clear();
      _pendingFrame?.Dispose();
      _pendingFrame = null;
    }
  }

  internal static long PrimeProcessedScrollAttemptsAfterBaseline(long scrollAttempts, long processedScrollAttempts)
  {
    return Math.Max(scrollAttempts, processedScrollAttempts);
  }

  internal static int GetScrollSettleDelayMs(long lastScrollAt, long now, int frameIntervalMs)
  {
    var settleMs = Math.Clamp(frameIntervalMs, 100, 350);
    return (int)Math.Clamp(settleMs - (now - lastScrollAt), 0, settleMs);
  }

  internal static bool ShouldAutoStopForNoChange(
    int noChangeCount,
    int noChangeRequired,
    int acceptedFrames,
    bool isAutoScrolling = true,
    long unchangedDurationMs = long.MaxValue,
    bool hasScrollableContent = true)
  {
    if (!isAutoScrolling || acceptedFrames < 1 || !hasScrollableContent)
      return false;

    return acceptedFrames == 1
      ? noChangeCount >= noChangeRequired * 2 && unchangedDurationMs >= 5000
      : noChangeCount >= noChangeRequired && unchangedDurationMs >= 5000;
  }

  internal void InitializeBaseline(Bitmap frame)
  {
    var gray = LongScreenshotFrameMatcher.Read(frame);
    lock (_syncRoot)
    {
      _segments.Add((Bitmap)frame.Clone());
      _previousAcceptedGray = gray;
      _previousCapturedGray = _previousAcceptedGray;
      _capturedFrames = 1;
      _acceptedFrames = 1;
      _totalHeight = frame.Height;
      _noChangeCount = 0;
      _skipCount = 0;
      _lastMad = 0;
      RunState = LongScreenshotRunState.Running;
      _processedScrollAttempts = PrimeProcessedScrollAttemptsAfterBaseline(
        Interlocked.Read(ref _scrollAttempts), _processedScrollAttempts);
      RaiseProgressLocked("LongScreenshot_Status_Running", frame);
    }
  }

  internal LongScreenshotStopReason? ProcessCapturedFrame(Bitmap frame, bool isAutoScrolling, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    var current = LongScreenshotFrameMatcher.Read(frame);
    GrayFrame? previousAccepted;
    GrayFrame? previousCaptured;
    WinRect region;
    int fixedLeftPx;
    int fixedRightPx;
    bool retryingAutoFrame;
    lock (_syncRoot)
    {
      if (_disposed || RunState != LongScreenshotRunState.Running || _stopRequested)
        return null;
      previousAccepted = _previousAcceptedGray;
      previousCaptured = _previousCapturedGray;
      region = _region;
      fixedLeftPx = _fixedLeftPx;
      fixedRightPx = _fixedRightPx;
      retryingAutoFrame = isAutoScrolling && _autoMismatchRetries > 0;
    }

    // Keep the expensive search outside the session lock so Pause/Stop remain responsive.
    var difference = previousCaptured is null ? 100 : LongScreenshotFrameMatcher.CalculateDifference(previousCaptured, current);
    var noChangeThreshold = Math.Clamp(_rawSettings.NoChangeDiffThresholdPercent, 0.1, 10.0);
    var overlap = (difference > noChangeThreshold || retryingAutoFrame) && previousAccepted is not null
      ? LongScreenshotFrameMatcher.Match(previousAccepted, current, ct, fixedLeftPx, fixedRightPx)
      : null;
    lock (_syncRoot)
    {
      if (_disposed || RunState != LongScreenshotRunState.Running || _stopRequested || region != _region ||
          !ReferenceEquals(previousAccepted, _previousAcceptedGray))
        return null;

      _capturedFrames++;
      _lastMad = difference;
      _previousCapturedGray = current;
      if (_lastMad <= noChangeThreshold && !retryingAutoFrame)
      {
        if (_noChangeCount == 0) _noChangeStartedAt = Environment.TickCount64;
        _noChangeCount++;
        var shouldStop = ShouldAutoStopForNoChange(_noChangeCount,
          Math.Clamp(_rawSettings.NoChangeConsecutiveCount, 2, 10), _acceptedFrames,
          isAutoScrolling, Environment.TickCount64 - _noChangeStartedAt,
          LongScreenshotFrameMatcher.HasScrollableContent(current, _fixedLeftPx, _fixedRightPx));
        RaiseProgressLocked(shouldStop ? "LongScreenshot_Status_AutoStopNoChange" : "LongScreenshot_Status_WaitingForScroll", frame);
        return shouldStop ? LongScreenshotStopReason.AutoReachedBottom : null;
      }

      _noChangeCount = 0;
      if (overlap is null)
        return LongScreenshotStopReason.Error;

      _lastMad = overlap.MadPercent;
      if (!overlap.IsMatch)
      {
        if (isAutoScrolling && _autoScrollEnabled && _autoMismatchRetries < 2)
        {
          // Re-capture this position before asking for manual alignment. Never
          // send another wheel input while a frame is waiting to be matched.
          _autoMismatchRetries++;
          RaiseProgressLocked("LongScreenshot_Status_WaitingForScroll", frame);
          return null;
        }

        _autoMismatchRetries = 0;
        _skipCount++;
        _pendingFrame?.Dispose();
        _pendingFrame = (Bitmap)frame.Clone();
        _pendingGray = current;
        _pendingMad = overlap.MadPercent;
        _autoScrollEnabled = false;
        AddMarkerLocked(LongScreenshotMarkerStatus.Failed, overlap.MadPercent);
        RunState = LongScreenshotRunState.PendingFix;
        RaiseProgressLocked("LongScreenshot_Status_PendingFix", frame);
        return null;
      }

      _skipCount = 0;
      _autoMismatchRetries = 0;
      if (isAutoScrolling)
        _autoScrollController.ObserveAcceptedScroll(frame.Height, frame.Height - overlap.OverlapPx - overlap.TrimPreviousBottomPx);
      if (overlap.FixedLeftPx > _fixedLeftPx || overlap.FixedRightPx > _fixedRightPx)
      {
        _fixedLeftPx = Math.Max(_fixedLeftPx, overlap.FixedLeftPx);
        _fixedRightPx = Math.Max(_fixedRightPx, overlap.FixedRightPx);
        foreach (var segment in _segments.Skip(1))
          LongScreenshotFrameMatcher.RemoveRepeatedSidebars(segment, frame, _fixedLeftPx, _fixedRightPx);
      }
      TryAppendFrameLocked(frame, current, overlap.OverlapPx, LongScreenshotMarkerStatus.Matched, overlap.MadPercent, overlap.TrimPreviousBottomPx);
      RaiseProgressLocked("LongScreenshot_Status_FrameAdded", frame);
      return null;
    }
  }

  private async Task CaptureLoopAsync(CancellationToken ct)
  {
    var frameIntervalMs = Math.Clamp(_rawSettings.FrameIntervalMs, 100, 2000);
    var maxFrames = Math.Clamp(_rawSettings.MaxFrames, 20, 500);
    var maxHeight = Math.Clamp(_rawSettings.MaxTotalHeightPx, 5000, 200000);

    LongScreenshotStopReason stopReason;

    try
    {
      ct.ThrowIfCancellationRequested();

      Bitmap? firstFrame;
      WinRect captureRegion;
      lock (_syncRoot)
      {
        captureRegion = _region;
      }

      if (captureRegion.Width <= 1 || captureRegion.Height <= 1)
      {
        stopReason = LongScreenshotStopReason.NoFrames;
        FinishSession(stopReason);
        return;
      }

      // Let overlay/toolbar transitions settle before first baseline capture.
      await Task.Delay(220, ct);

      firstFrame = await LongScreenshotFrameStabilizer.CaptureAsync(() => CaptureFrameWithHooks(captureRegion), ct);
      if (firstFrame is null)
      {
        stopReason = LongScreenshotStopReason.NoFrames;
        FinishSession(stopReason);
        return;
      }

      using (firstFrame) { InitializeBaseline(firstFrame); }

      stopReason = LongScreenshotStopReason.CompletedByUser;

      while (true)
      {
        ct.ThrowIfCancellationRequested();

        LongScreenshotRunState state;
        bool shouldStop;
        lock (_syncRoot)
        {
          state = RunState;
          shouldStop = _stopRequested;
        }

        if (shouldStop)
        {
          stopReason = LongScreenshotStopReason.CompletedByUser;
          break;
        }

        if (state == LongScreenshotRunState.Paused || state == LongScreenshotRunState.PendingFix)
        {
          await Task.Delay(60, ct);
          continue;
        }

        var shouldStopLoop = false;
        lock (_syncRoot)
        {
          if (_acceptedFrames >= maxFrames)
          {
            stopReason = LongScreenshotStopReason.MaxFramesReached;
            shouldStopLoop = true;
          }
          else if (_totalHeight >= maxHeight)
          {
            stopReason = LongScreenshotStopReason.MaxHeightReached;
            shouldStopLoop = true;
          }
        }

        if (shouldStopLoop)
        {
          break;
        }

        bool isAutoScroll;
        bool retryAutoFrame;
        int wheelDelta;
        WinRect scrollTarget;
        lock (_syncRoot)
        {
          isAutoScroll = _autoScrollEnabled && RunState == LongScreenshotRunState.Running;
          retryAutoFrame = isAutoScroll && _autoMismatchRetries > 0;
          scrollTarget = _region;
          wheelDelta = isAutoScroll && !retryAutoFrame ? _autoScrollController.GetWheelDelta(scrollTarget.Height) : 0;
        }

        if (isAutoScroll && !retryAutoFrame)
        {
          if (!_scrollInput.TryScroll(scrollTarget, wheelDelta))
          {
            lock (_syncRoot)
            {
              if (RunState == LongScreenshotRunState.Running && !_stopRequested)
              {
                _autoScrollEnabled = false;
                RunState = LongScreenshotRunState.Paused;
                RaiseProgressLocked("LongScreenshot_Status_AutoScrollUnavailable", null);
              }
            }
            continue;
          }
          NotifyScrollAttempt();
        }

        await Task.Delay(frameIntervalMs, ct);

        if (Interlocked.Read(ref _scrollAttempts) == _processedScrollAttempts && !retryAutoFrame)
        {
          continue;
        }

        // A wheel event can arrive just before this polling interval ends.
        // Wait from the actual input time so browser smooth scrolling settles,
        // rather than accepting an intermediate position and losing overlap.
        var settleDelay = GetScrollSettleDelayMs(Volatile.Read(ref _lastScrollAttemptAt), Environment.TickCount64, frameIntervalMs);
        while (settleDelay > 0)
        {
          await Task.Delay(settleDelay, ct);
          lock (_syncRoot)
          {
            if (_stopRequested || RunState != LongScreenshotRunState.Running)
              break;
          }
          settleDelay = GetScrollSettleDelayMs(Volatile.Read(ref _lastScrollAttemptAt), Environment.TickCount64, frameIntervalMs);
        }

        _processedScrollAttempts = Interlocked.Read(ref _scrollAttempts);

        lock (_syncRoot)
        {
          if (_stopRequested || RunState != LongScreenshotRunState.Running)
            continue;
          captureRegion = _region;
        }

        using var currentFrame = isAutoScroll
          ? await LongScreenshotFrameStabilizer.CaptureAsync(() => CaptureFrameWithHooks(captureRegion), ct)
          : CaptureFrameWithHooks(captureRegion);
        if (currentFrame is null)
        {
          stopReason = LongScreenshotStopReason.Error;
          break;
        }

        var frameStopReason = ProcessCapturedFrame(currentFrame, isAutoScroll, ct);
        if (frameStopReason is not null)
        {
          stopReason = frameStopReason.Value;
          break;
        }
      }

      lock (_syncRoot)
      {
        if (_canceled)
        {
          stopReason = LongScreenshotStopReason.Canceled;
          RunState = LongScreenshotRunState.Canceled;
        }
      }

      FinishSession(stopReason);
    }
    catch (OperationCanceledException)
    {
      FinishSession(LongScreenshotStopReason.Canceled);
    }
    catch
    {
      FinishSession(LongScreenshotStopReason.Error);
    }
  }

  internal void FinishSession(LongScreenshotStopReason stopReason)
  {
    LongScreenshotResult result;

    lock (_syncRoot)
    {
      if (_result is not null)
      {
        return;
      }

      if (stopReason != LongScreenshotStopReason.Canceled)
      {
        RunState = LongScreenshotRunState.Completed;
      }

      var stitched = BuildFinalBitmap(_segments);
      BitmapSource? source = null;
      if (stitched is not null)
      {
        source = ConvertToBitmapSource(stitched);
        stitched.Dispose();
      }

      result = new LongScreenshotResult
      {
        Image = source,
        CapturedFrames = _capturedFrames,
        AcceptedFrames = _acceptedFrames,
        TotalHeightPx = _totalHeight,
        StopReason = stopReason,
        Markers = _markers.ToArray(),
      };

      _result = result;
      RaiseProgressLocked(
        result.Image is null ? "LongScreenshot_Status_NoResult" : "LongScreenshot_Status_Completed",
        null);
    }

    Completed?.Invoke(result);
  }

  private bool TryAppendFrameLocked(
    Bitmap frame,
    GrayFrame frameGray,
    int overlapPx,
    LongScreenshotMarkerStatus markerStatus,
    double madPercent,
    int trimPreviousBottomPx = 0)
  {
    var appendHeight = frame.Height - overlapPx;
    if (appendHeight <= 0)
    {
      return false;
    }

    var appendRect = new WinRect(0, overlapPx, frame.Width, appendHeight);
    var appendedSegment = frame.Clone(appendRect, PixelFormat.Format32bppArgb);
    LongScreenshotFrameMatcher.RemoveRepeatedSidebars(appendedSegment, frame, _fixedLeftPx, _fixedRightPx);
    TrimPreviousTailLocked(trimPreviousBottomPx);
    _segments.Add(appendedSegment);

    _totalHeight += appendHeight;
    _acceptedFrames++;

    _previousAcceptedGray = frameGray;

    AddMarkerLocked(markerStatus, madPercent);
    return true;
  }

  private void TrimPreviousTailLocked(int pixels)
  {
    while (pixels > 0 && _segments.Count > 0)
    {
      var index = _segments.Count - 1;
      var previous = _segments[index];
      var trim = Math.Min(pixels, previous.Height);
      if (trim == previous.Height)
        _segments.RemoveAt(index);
      else
        _segments[index] = previous.Clone(new WinRect(0, 0, previous.Width, previous.Height - trim), PixelFormat.Format32bppArgb);
      previous.Dispose();
      pixels -= trim;
      _totalHeight -= trim;
    }
  }

  private void AddMarkerLocked(LongScreenshotMarkerStatus status, double madPercent)
  {
    var markerIndex = _markers.Count;
    var maxFrames = Math.Clamp(_rawSettings.MaxFrames, 20, 500);
    var ratio = maxFrames <= 1
      ? 0
      : Math.Clamp((double)Math.Max(0, _capturedFrames - 1) / (maxFrames - 1), 0, 1);

    _markers.Add(new LongScreenshotMarker(markerIndex, status, ratio, madPercent));
  }

  private void RaiseProgressLocked(string statusKey, Bitmap? currentFrame)
  {
    var currentPreview = currentFrame is null ? null : CreatePreview(currentFrame);
    var stitchedPreview = BuildTailPreview(_segments);

    var progress = new LongScreenshotProgress
    {
      CapturedFrames = _capturedFrames,
      AcceptedFrames = _acceptedFrames,
      TotalHeightPx = _totalHeight,
      ConsecutiveNoChange = _noChangeCount,
      ConsecutiveSkips = _skipCount,
      LastMadPercent = _lastMad,
      StatusKey = statusKey,
      CurrentFramePreview = currentPreview,
      StitchedPreview = stitchedPreview,
      Markers = _markers.ToArray(),
      HasPendingMismatch = RunState == LongScreenshotRunState.PendingFix,
      IsAutoScrolling = _autoScrollEnabled,
      RunState = RunState,
    };

    ProgressChanged?.Invoke(progress);
  }

  private static int CalculateManualOverlap(int frameHeight, double ratioY)
  {
    var min = Math.Max(MinOverlapPx, (int)(frameHeight * MinOverlapRatio));
    var max = Math.Min((int)(frameHeight * MaxOverlapRatio), frameHeight - 1);
    if (max <= min)
    {
      return min;
    }

    var clampedRatio = Math.Clamp(ratioY, 0, 1);
    return min + (int)Math.Round((max - min) * clampedRatio);
  }

  /// <summary>
  /// Invokes <see cref="BeforeCapture"/>, captures the screen region,
  /// then invokes <see cref="AfterCapture"/>.
  /// This allows the coordinator to temporarily hide overlay windows
  /// so they don't appear in the captured frame.
  /// </summary>
  private Bitmap? CaptureFrameWithHooks(WinRect region)
  {
    try
    {
      BeforeCapture?.Invoke();

      // Give DWM at least one composition cycle to remove hidden overlays
      // from the screen buffer before BitBlt captures the region.
      if (BeforeCapture is not null)
      {
        Thread.Sleep(50);
      }

      try
      {
        var frame = CaptureFrame(region);
        if (frame is not null)
        {
          _scrollInput.Bind(region);
          CapturedFrameObserver?.Invoke(frame);
        }
        return frame;
      }
      finally
      {
        AfterCapture?.Invoke();
      }
    }
    catch
    {
      return null;
    }
  }

  private static Bitmap? CaptureFrame(WinRect region)
  {
    try
    {
      var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
      using var graphics = Graphics.FromImage(bitmap);
      graphics.CopyFromScreen(region.X, region.Y, 0, 0, new Size(region.Width, region.Height));
      ForceOpaqueAlpha(bitmap);
      return bitmap;
    }
    catch
    {
      return null;
    }
  }

  private static Bitmap? BuildFinalBitmap(IReadOnlyList<Bitmap> segments)
  {
    if (segments.Count == 0)
    {
      return null;
    }

    var width = segments[0].Width;
    var totalHeight = segments.Sum(s => s.Height);

    if (width <= 0 || totalHeight <= 0)
    {
      return null;
    }

    var output = new Bitmap(width, totalHeight, PixelFormat.Format32bppArgb);
    using var graphics = Graphics.FromImage(output);
    graphics.CompositingMode = CompositingMode.SourceCopy;
    graphics.Clear(System.Drawing.Color.Transparent);

    var offsetY = 0;
    foreach (var segment in segments)
    {
      graphics.DrawImageUnscaled(segment, 0, offsetY);
      offsetY += segment.Height;
    }

    ForceOpaqueAlpha(output);

    return output;
  }

  private static BitmapSource BuildTailPreview(IReadOnlyList<Bitmap> segments)
  {
    if (segments.Count == 0)
    {
      return EmptyPreview();
    }

    var take = Math.Min(4, segments.Count);
    var tail = segments.Skip(segments.Count - take).ToArray();
    var width = tail.Max(s => s.Width);
    var totalHeight = tail.Sum(s => s.Height);

    using var bitmap = new Bitmap(width, totalHeight, PixelFormat.Format32bppArgb);
    using var graphics = Graphics.FromImage(bitmap);
    graphics.Clear(System.Drawing.Color.Transparent);

    var y = 0;
    foreach (var item in tail)
    {
      graphics.DrawImage(item, 0, y, item.Width, item.Height);
      y += item.Height;
    }

    ForceOpaqueAlpha(bitmap);

    return CreatePreview(bitmap);
  }

  private static BitmapSource EmptyPreview()
  {
    using var bitmap = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
    return CreatePreview(bitmap);
  }

  private static BitmapSource ConvertToBitmapSource(Bitmap bitmap)
  {
    var bitmapData = bitmap.LockBits(
      new WinRect(0, 0, bitmap.Width, bitmap.Height),
      ImageLockMode.ReadOnly,
      bitmap.PixelFormat);

    try
    {
      var source = BitmapSource.Create(
        bitmapData.Width,
        bitmapData.Height,
        96,
        96,
        System.Windows.Media.PixelFormats.Bgra32,
        null,
        bitmapData.Scan0,
        bitmapData.Stride * bitmapData.Height,
        bitmapData.Stride);

      source.Freeze();
      return source;
    }
    finally
    {
      bitmap.UnlockBits(bitmapData);
    }
  }

  private static void ForceOpaqueAlpha(Bitmap bitmap)
  {
    if (bitmap.PixelFormat != PixelFormat.Format32bppArgb &&
        bitmap.PixelFormat != PixelFormat.Format32bppPArgb)
    {
      return;
    }

    var lockRect = new WinRect(0, 0, bitmap.Width, bitmap.Height);
    var bitmapData = bitmap.LockBits(lockRect, ImageLockMode.ReadWrite, bitmap.PixelFormat);
    try
    {
      var strideBytes = Math.Abs(bitmapData.Stride);
      var raw = new byte[strideBytes * bitmap.Height];
      Marshal.Copy(bitmapData.Scan0, raw, 0, raw.Length);

      for (var y = 0; y < bitmap.Height; y++)
      {
        var row = bitmapData.Stride > 0
          ? y * strideBytes
          : (bitmap.Height - 1 - y) * strideBytes;
        var rowEnd = row + (bitmap.Width * 4);
        for (var i = row + 3; i < rowEnd; i += 4)
        {
          raw[i] = 255;
        }
      }

      Marshal.Copy(raw, 0, bitmapData.Scan0, raw.Length);
    }
    finally
    {
      bitmap.UnlockBits(bitmapData);
    }
  }

  private static BitmapSource CreatePreview(Bitmap bitmap)
  {
    const int maxWidth = 240;
    const int maxHeight = 180;

    var source = ConvertToBitmapSource(bitmap);
    if (source.PixelWidth <= maxWidth && source.PixelHeight <= maxHeight)
    {
      return source;
    }

    var scale = Math.Min((double)maxWidth / source.PixelWidth, (double)maxHeight / source.PixelHeight);
    var transformed = new TransformedBitmap(source, new WpfScaleTransform(scale, scale));
    transformed.Freeze();
    return transformed;
  }

}
