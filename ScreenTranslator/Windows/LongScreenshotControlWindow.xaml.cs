using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

using ScreenTranslator.Interop;
using ScreenTranslator.Services;

using WinFormsScreen = System.Windows.Forms.Screen;
using WinRect = System.Drawing.Rectangle;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfRect = System.Windows.Rect;
using WpfSize = System.Windows.Size;

namespace ScreenTranslator.Windows;

public sealed partial class LongScreenshotControlWindow : Window
{
  private static readonly TimeSpan StartupClickDebounce = TimeSpan.FromMilliseconds(250);
  private static readonly Geometry PauseIconGeometry = CreateFrozenGeometry("M 3,2 H 6 V 12 H 3 Z M 8,2 H 11 V 12 H 8 Z");
  private static readonly Geometry PlayIconGeometry = CreateFrozenGeometry("M 3,2 L 12,7 L 3,12 Z");

  private static readonly SolidColorBrush StatusRunningBrush = CreateFrozenBrush(WpfColor.FromRgb(16, 185, 129));
  private static readonly SolidColorBrush StatusAutoBrush = CreateFrozenBrush(WpfColor.FromRgb(56, 189, 248));
  private static readonly SolidColorBrush StatusPausedBrush = CreateFrozenBrush(WpfColor.FromRgb(245, 158, 11));
  private static readonly SolidColorBrush StatusPendingBrush = CreateFrozenBrush(WpfColor.FromRgb(239, 68, 68));

  private static readonly SolidColorBrush ActiveToggleBg = CreateFrozenBrush(WpfColor.FromArgb(58, 14, 165, 233));
  private static readonly SolidColorBrush ActiveToggleBorder = CreateFrozenBrush(WpfColor.FromArgb(155, 56, 189, 248));
  private static readonly SolidColorBrush ActiveToggleFg = CreateFrozenBrush(WpfColor.FromRgb(125, 211, 252));
  private static readonly SolidColorBrush DefaultToggleBg = CreateFrozenBrush(WpfColor.FromArgb(20, 255, 255, 255));
  private static readonly SolidColorBrush DefaultToggleBorder = CreateFrozenBrush(WpfColor.FromArgb(31, 255, 255, 255));
  private static readonly SolidColorBrush DefaultToggleFg = CreateFrozenBrush(WpfColor.FromRgb(229, 231, 235));

  private readonly DateTime _shownAtUtc = DateTime.UtcNow;

  public event Action? PauseResumeRequested;
  public event Action? StopRequested;
  public event Action? CancelRequested;
  public event Action? TogglePreviewRequested;
  public event Action? SkipRequested;
  public event Action? CopyRequested;
  public event Action? SaveRequested;
  public event Action? PinRequested;
  public event Action? CloseRequested;
  public event Action? AutoScrollRequested;

  public LongScreenshotControlWindow()
  {
    InitializeComponent();

    PauseResumeButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      PauseResumeRequested?.Invoke();
    };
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
    TogglePreviewButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      TogglePreviewRequested?.Invoke();
    };
    SkipButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      SkipRequested?.Invoke();
    };
    CopyButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      CopyRequested?.Invoke();
    };
    SaveButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      SaveRequested?.Invoke();
    };
    PinButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      PinRequested?.Invoke();
    };
    CloseButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      CloseRequested?.Invoke();
    };
    AutoScrollButton.Click += (_, _) =>
    {
      if (ShouldIgnoreStartupClick())
      {
        return;
      }

      AutoScrollRequested?.Invoke();
    };

    MouseLeftButtonDown += (_, e) =>
    {
      if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
      {
        try { DragMove(); } catch { }
      }
    };

    StateTitleText.Text = LocalizationService.GetString("LongScreenshot_State_Manual", "Manual Scroll");
    HintText.Text = LocalizationService.GetString("LongScreenshot_Hint_RunningManual", "Scroll the page manually to capture.");
  }

  private static SolidColorBrush CreateFrozenBrush(WpfColor color)
  {
    var brush = new SolidColorBrush(color);
    brush.Freeze();
    return brush;
  }

  private static Geometry CreateFrozenGeometry(string pathData)
  {
    var geometry = Geometry.Parse(pathData);
    geometry.Freeze();
    return geometry;
  }

  internal static bool ShouldHandleStartupClick(DateTime shownAtUtc, DateTime nowUtc)
  {
    return nowUtc - shownAtUtc >= StartupClickDebounce;
  }

  private bool ShouldIgnoreStartupClick()
  {
    return !ShouldHandleStartupClick(_shownAtUtc, DateTime.UtcNow);
  }

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);
    var hwnd = new WindowInteropHelper(this).Handle;
    var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
    ex |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
    NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);

    // Exclude from screen capture so it doesn't appear in long-screenshot frames.
    NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
  }

  public void FocusWindow()
  {
    if (!IsVisible)
    {
      return;
    }

    Topmost = true;
  }

  public void PositionNearSelection(WinRect captureRegion, double dpiScaleX, double dpiScaleY)
  {
    var scaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var scaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
    var winWidth = ActualWidth > 1 ? ActualWidth : (DesiredSize.Width > 1 ? DesiredSize.Width : 580);
    var winHeight = ActualHeight > 1 ? ActualHeight : (DesiredSize.Height > 1 ? DesiredSize.Height : 68);

    var monitorWorkPx = WinFormsScreen.FromRectangle(captureRegion).WorkingArea;
    var work = new WpfRect(
      monitorWorkPx.Left / scaleX,
      monitorWorkPx.Top / scaleY,
      Math.Max(1, monitorWorkPx.Width / scaleX),
      Math.Max(1, monitorWorkPx.Height / scaleY));

    var leftDip = captureRegion.Left / scaleX;
    var topDip = captureRegion.Top / scaleY;
    var widthDip = captureRegion.Width / scaleX;
    var heightDip = captureRegion.Height / scaleY;

    const double gap = 8;
    var desiredLeft = leftDip + widthDip - winWidth;
    if (desiredLeft < work.Left)
    {
      desiredLeft = leftDip;
    }

    var desiredTop = topDip + heightDip + gap;
    if (desiredTop + winHeight > work.Bottom)
    {
      desiredTop = topDip - winHeight - gap;
    }

    Left = Math.Clamp(desiredLeft, work.Left, Math.Max(work.Left, work.Right - winWidth));
    Top = Math.Clamp(desiredTop, work.Top, Math.Max(work.Top, work.Bottom - winHeight));
  }

  public void UpdateRunState(LongScreenshotRunState state, LongScreenshotProgress? progress, WinRect region)
  {
    if (progress is not null)
    {
      UpdateMetrics(progress.AcceptedFrames, progress.TotalHeightPx);

      if (state == LongScreenshotRunState.PendingFix)
      {
        StateTitleText.Text = LocalizationService.GetString("LongScreenshot_State_PendingFix", "Fix Seam");
        StatusDot.Fill = StatusPendingBrush;
        HintText.Text = LocalizationService.GetString(
          "LongScreenshot_Hint_PendingFix",
          "Match failed. Click stitched preview to choose seam or click Skip.");
      }
      else if (state == LongScreenshotRunState.Paused)
      {
        StateTitleText.Text = LocalizationService.GetString("LongScreenshot_State_Paused", "Paused");
        StatusDot.Fill = StatusPausedBrush;
        HintText.Text = LocalizationService.GetString(
          "LongScreenshot_Hint_Paused",
          "Paused. You can drag/resize the frame then click Continue.");
      }
      else if (state == LongScreenshotRunState.Running)
      {
        StateTitleText.Text = progress.IsAutoScrolling
          ? LocalizationService.GetString("LongScreenshot_State_Auto", "Auto Scrolling")
          : LocalizationService.GetString("LongScreenshot_State_Manual", "Manual Scroll");
        StatusDot.Fill = progress.IsAutoScrolling ? StatusAutoBrush : StatusRunningBrush;
        HintText.Text = progress.StatusKey == "LongScreenshot_Status_WaitingForScroll"
          ? LocalizationService.GetString("LongScreenshot_Status_WaitingForScroll", "No new content; keep scrolling or click Stop")
          : progress.IsAutoScrolling
          ? LocalizationService.GetString(
              "LongScreenshot_Hint_AutoScroll",
              "Auto scrolling... Click Manual or Pause to stop.")
          : LocalizationService.GetString(
              "LongScreenshot_Hint_RunningManual",
              "Scroll the page manually to capture.");
      }
    }
    else
    {
      StateTitleText.Text = state switch
      {
        LongScreenshotRunState.Paused => LocalizationService.GetString("LongScreenshot_State_Paused", "Paused"),
        LongScreenshotRunState.PendingFix => LocalizationService.GetString("LongScreenshot_State_PendingFix", "Fix Seam"),
        _ => LocalizationService.GetString("LongScreenshot_State_Manual", "Manual Scroll"),
      };
      StatusDot.Fill = state switch
      {
        LongScreenshotRunState.Paused => StatusPausedBrush,
        LongScreenshotRunState.PendingFix => StatusPendingBrush,
        _ => StatusRunningBrush,
      };
    }

    PauseResumeButton.Visibility = state == LongScreenshotRunState.PendingFix
      ? Visibility.Collapsed
      : Visibility.Visible;
    AutoScrollButton.Visibility = state == LongScreenshotRunState.Running
      ? Visibility.Visible
      : Visibility.Collapsed;
    SkipButton.Visibility = state == LongScreenshotRunState.PendingFix
      ? Visibility.Visible
      : Visibility.Collapsed;
    StopButton.Visibility = Visibility.Visible;
    CancelButton.Visibility = Visibility.Visible;
    TogglePreviewButton.Visibility = Visibility.Visible;

    CopyButton.Visibility = Visibility.Collapsed;
    SaveButton.Visibility = Visibility.Collapsed;
    PinButton.Visibility = Visibility.Collapsed;
    CloseButton.Visibility = Visibility.Collapsed;

    var isPaused = state == LongScreenshotRunState.Paused;
    PauseResumeIcon.Data = isPaused ? PlayIconGeometry : PauseIconGeometry;
    var pauseResumeLabel = isPaused
      ? LocalizationService.GetString("LongScreenshot_Btn_Resume", "Continue")
      : LocalizationService.GetString("LongScreenshot_Btn_Pause", "Pause");
    PauseResumeText.Text = pauseResumeLabel;
    PauseResumeButton.ToolTip = pauseResumeLabel;
  }

  public void SetPreviewVisible(bool isVisible)
  {
    ApplyToggleStyle(TogglePreviewButton, isVisible);
    TogglePreviewText.Text = LocalizationService.GetString("LongScreenshot_Btn_Preview", "Preview");
    TogglePreviewButton.ToolTip = isVisible
      ? LocalizationService.GetString("LongScreenshot_Btn_HidePreview", "Hide Preview")
      : LocalizationService.GetString("LongScreenshot_Btn_ShowPreview", "Show Preview");
  }

  public void SetAutoScrollState(bool enabled)
  {
    ApplyToggleStyle(AutoScrollButton, enabled);
    var label = enabled
      ? LocalizationService.GetString("LongScreenshot_Btn_AutoScrollOff", "Manual")
      : LocalizationService.GetString("LongScreenshot_Btn_AutoScroll", "Auto Scroll");
    AutoScrollText.Text = label;
    AutoScrollButton.ToolTip = label;
  }

  public void SetHint(string message)
  {
    HintText.Text = message;
  }

  internal static string BuildResultHint(LongScreenshotResult result, string? autoSavedPath)
  {
    var reason = result.StopReason.ToString();
    return string.IsNullOrWhiteSpace(autoSavedPath)
      ? $"Long screenshot finished. reason={reason}, captured={result.CapturedFrames}, accepted={result.AcceptedFrames}"
      : $"Long screenshot finished. reason={reason}, captured={result.CapturedFrames}, accepted={result.AcceptedFrames}, saved={autoSavedPath}";
  }

  public void ShowResultState(LongScreenshotResult result, string? autoSavedPath, bool hasImage)
  {
    PauseResumeButton.Visibility = Visibility.Collapsed;
    AutoScrollButton.Visibility = Visibility.Collapsed;
    StopButton.Visibility = Visibility.Collapsed;
    CancelButton.Visibility = Visibility.Collapsed;
    SkipButton.Visibility = Visibility.Collapsed;

    TogglePreviewButton.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
    CopyButton.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
    SaveButton.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
    PinButton.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
    CloseButton.Visibility = Visibility.Visible;

    StateTitleText.Text = LocalizationService.GetString("LongScreenshot_State_Done", "Finished");
    StatusDot.Fill = StatusRunningBrush;
    UpdateMetrics(result.AcceptedFrames, result.TotalHeightPx);
    HintText.Text = BuildResultHint(result, autoSavedPath);
  }

  private void UpdateMetrics(int acceptedFrames, int totalHeightPx)
  {
    if (acceptedFrames <= 0 && totalHeightPx <= 0)
    {
      MetricsBadge.Visibility = Visibility.Collapsed;
      return;
    }

    MetricsText.Text = string.Format(
      LocalizationService.GetString("LongScreenshot_Metrics", "{0} frames · {1} px"),
      acceptedFrames,
      totalHeightPx);
    MetricsBadge.Visibility = Visibility.Visible;
  }

  private static void ApplyToggleStyle(WpfButton button, bool isActive)
  {
    button.Background = isActive ? ActiveToggleBg : DefaultToggleBg;
    button.BorderBrush = isActive ? ActiveToggleBorder : DefaultToggleBorder;
    button.Foreground = isActive ? ActiveToggleFg : DefaultToggleFg;
  }
}
