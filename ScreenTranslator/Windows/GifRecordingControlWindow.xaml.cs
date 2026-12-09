using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

using ScreenTranslator.Interop;
using ScreenTranslator.Services;

using WinRect = System.Drawing.Rectangle;
using WpfColor = System.Windows.Media.Color;
using WpfRect = System.Windows.Rect;
using WpfSize = System.Windows.Size;

namespace ScreenTranslator.Windows;

public sealed partial class GifRecordingControlWindow : Window
{
  internal static readonly TimeSpan StartupClickDebounce = TimeSpan.FromMilliseconds(250);

  private static readonly SolidColorBrush RecNormalBg = CreateFrozenBrush(WpfColor.FromArgb(42, 239, 68, 68));
  private static readonly SolidColorBrush RecNormalBorder = CreateFrozenBrush(WpfColor.FromArgb(102, 239, 68, 68));
  private static readonly SolidColorBrush RecNormalDot = CreateFrozenBrush(WpfColor.FromRgb(239, 68, 68));
  private static readonly SolidColorBrush RecNormalFg = CreateFrozenBrush(WpfColor.FromRgb(252, 165, 165));

  private static readonly SolidColorBrush EncodingBg = CreateFrozenBrush(WpfColor.FromArgb(42, 245, 158, 11));
  private static readonly SolidColorBrush EncodingBorder = CreateFrozenBrush(WpfColor.FromArgb(115, 245, 158, 11));
  private static readonly SolidColorBrush EncodingDot = CreateFrozenBrush(WpfColor.FromRgb(245, 158, 11));
  private static readonly SolidColorBrush EncodingFg = CreateFrozenBrush(WpfColor.FromRgb(253, 230, 138));

  private DateTime _shownAtUtc = DateTime.MinValue;
  private double _progressFraction;

  public event Action? StopRequested;
  public event Action? CancelRequested;
  public event Action<bool>? KeyDisplayChanged;

  public GifRecordingControlWindow()
  {
    InitializeComponent();

    StopButtonText.Text = LocalizationService.GetString("LongScreenshot_Btn_Stop", "Stop");
    StopButton.ToolTip = LocalizationService.GetString("GifRecording_Btn_StopSave", "Stop & Save");
    CancelButton.ToolTip = LocalizationService.GetString("LongScreenshot_Btn_Cancel", "Cancel");

    var maxDuration = TimeSpan.FromSeconds(GifRecordingDefaults.MaxDurationSeconds);
    DurationText.Text = $" / {maxDuration:mm\\:ss}";
    FpsText.Text = $"{1000 / GifRecordingDefaults.FrameIntervalMs} FPS";
    HintText.Text = BuildRecordingHint(TimeSpan.Zero);

    ProgressTrack.SizeChanged += (_, _) => UpdateProgressBarWidth();
    KeyDisplayToggle.Checked += (_, _) => KeyDisplayChanged?.Invoke(true);
    KeyDisplayToggle.Unchecked += (_, _) => KeyDisplayChanged?.Invoke(false);

    StopButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      StopRequested?.Invoke();
    };

    CancelButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      CancelRequested?.Invoke();
    };

    MouseLeftButtonDown += (_, e) =>
    {
      if (e.LeftButton == MouseButtonState.Pressed)
      {
        try { DragMove(); } catch { }
      }
    };
  }

  private static SolidColorBrush CreateFrozenBrush(WpfColor color)
  {
    var brush = new SolidColorBrush(color);
    brush.Freeze();
    return brush;
  }

  internal static bool ShouldHandleStartupClick(DateTime shownAtUtc, DateTime nowUtc)
  {
    return nowUtc - shownAtUtc >= StartupClickDebounce;
  }

  internal static double CalculateProgressFraction(TimeSpan elapsed)
  {
    return Math.Clamp(elapsed.TotalSeconds / GifRecordingDefaults.MaxDurationSeconds, 0, 1);
  }

  internal static string BuildRecordingHint(TimeSpan elapsed)
  {
    return string.Format(
      LocalizationService.GetString(
        "GifRecording_Hint_Recording",
        "Recording GIF {0:mm\\:ss} / {1:mm\\:ss} · {2} FPS"),
      elapsed,
      TimeSpan.FromSeconds(GifRecordingDefaults.MaxDurationSeconds),
      1000 / GifRecordingDefaults.FrameIntervalMs);
  }

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);
    var hwnd = new WindowInteropHelper(this).Handle;
    var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
    ex |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
    NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);
    NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
  }

  protected override void OnContentRendered(EventArgs e)
  {
    base.OnContentRendered(e);
    _shownAtUtc = DateTime.UtcNow;
  }

  public void FocusWindow()
  {
    if (!IsVisible)
    {
      return;
    }

    Topmost = true;
  }

  public bool PositionNearSelection(WinRect captureRegion, double dpiScaleX, double dpiScaleY)
  {
    const double gapDip = 10;
    var scaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var scaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
    var winWidth = ActualWidth > 1 ? ActualWidth : (DesiredSize.Width > 1 ? DesiredSize.Width : 370);
    var winHeight = ActualHeight > 1 ? ActualHeight : (DesiredSize.Height > 1 ? DesiredSize.Height : 66);

    var monitorWorkPx = Screen.FromRectangle(captureRegion).WorkingArea;
    var work = new WpfRect(
      monitorWorkPx.Left / scaleX,
      monitorWorkPx.Top / scaleY,
      Math.Max(1, monitorWorkPx.Width / scaleX),
      Math.Max(1, monitorWorkPx.Height / scaleY));

    var selection = new WpfRect(
      captureRegion.Left / scaleX,
      captureRegion.Top / scaleY,
      Math.Max(1, captureRegion.Width / scaleX),
      Math.Max(1, captureRegion.Height / scaleY));

    var candidates = new[]
    {
      new WpfRect(selection.Right - winWidth, selection.Bottom + gapDip, winWidth, winHeight),
      new WpfRect(selection.Right - winWidth, selection.Top - winHeight - gapDip, winWidth, winHeight),
      new WpfRect(selection.Right + gapDip, selection.Top, winWidth, winHeight),
      new WpfRect(selection.Left - winWidth - gapDip, selection.Top, winWidth, winHeight),
    };

    foreach (var candidate in candidates)
    {
      if (Fits(work, candidate) && !candidate.IntersectsWith(selection))
      {
        Left = candidate.Left;
        Top = candidate.Top;
        return true;
      }
    }

    foreach (var candidate in candidates)
    {
      var clamped = ClampToWorkArea(candidate, work);
      if (!clamped.IntersectsWith(selection))
      {
        Left = clamped.Left;
        Top = clamped.Top;
        return true;
      }
    }

    var fallback = ClampToWorkArea(new WpfRect(selection.Left, selection.Top, winWidth, winHeight), work);
    Left = fallback.Left;
    Top = fallback.Top;
    return false;
  }

  public void UpdateProgress(TimeSpan elapsed)
  {
    TimerPanel.Visibility = Visibility.Visible;
    HintText.Visibility = Visibility.Collapsed;
    ElapsedText.Text = $"{elapsed:mm\\:ss}";
    HintText.Text = BuildRecordingHint(elapsed);

    _progressFraction = CalculateProgressFraction(elapsed);
    var remainingSeconds = GifRecordingDefaults.MaxDurationSeconds - elapsed.TotalSeconds;
    ProgressFill.Background = remainingSeconds <= 5 ? EncodingDot : RecNormalDot;
    UpdateProgressBarWidth();
  }

  public void SetStoppingHint()
  {
    ApplyProcessingState(
      LocalizationService.GetString("GifRecording_Hint_Stopping", "Stopping GIF recording..."));
  }

  public void SetEncodingHint()
  {
    ApplyProcessingState(
      LocalizationService.GetString("GifRecording_Hint_Encoding", "Generating GIF file..."));
  }

  private void ApplyProcessingState(string message)
  {
    TimerPanel.Visibility = Visibility.Collapsed;
    HintText.Text = message;
    HintText.Visibility = Visibility.Visible;

    RecBadge.Background = EncodingBg;
    RecBadge.BorderBrush = EncodingBorder;
    RecDot.Fill = EncodingDot;
    RecBadgeText.Text = LocalizationService.GetString("GifRecording_Badge_Encoding", "ENCODING");
    RecBadgeText.Foreground = EncodingFg;

    StopButton.IsEnabled = false;
    KeyDisplayToggle.IsEnabled = false;
    ProgressFill.Background = EncodingDot;
    _progressFraction = 1.0;
    UpdateProgressBarWidth();
  }

  private void UpdateProgressBarWidth()
  {
    if (ProgressTrack.ActualWidth <= 0)
    {
      return;
    }

    ProgressFill.Width = ProgressTrack.ActualWidth * _progressFraction;
  }

  private bool ShouldIgnoreStartupClick()
  {
    return !ShouldHandleStartupClick(_shownAtUtc, DateTime.UtcNow);
  }

  private static bool Fits(WpfRect work, WpfRect candidate)
  {
    return candidate.Left >= work.Left &&
           candidate.Top >= work.Top &&
           candidate.Right <= work.Right &&
           candidate.Bottom <= work.Bottom;
  }

  private static WpfRect ClampToWorkArea(WpfRect candidate, WpfRect work)
  {
    var maxX = Math.Max(work.Left, work.Right - candidate.Width);
    var maxY = Math.Max(work.Top, work.Bottom - candidate.Height);
    var x = Math.Clamp(candidate.Left, work.Left, maxX);
    var y = Math.Clamp(candidate.Top, work.Top, maxY);
    return new WpfRect(x, y, candidate.Width, candidate.Height);
  }
}
