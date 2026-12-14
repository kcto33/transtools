using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;
using ScreenTranslator.Services;

using WinFormsScreen = System.Windows.Forms.Screen;
using WinRect = System.Drawing.Rectangle;
using WpfColor = System.Windows.Media.Color;
using WpfRect = System.Windows.Rect;

namespace ScreenTranslator.Windows;

public sealed partial class LongScreenshotPreviewWindow : Window
{
  private static readonly SolidColorBrush MarkerMatchedBrush = CreateFrozenBrush(WpfColor.FromRgb(16, 185, 129));
  private static readonly SolidColorBrush MarkerFailedBrush = CreateFrozenBrush(WpfColor.FromRgb(239, 68, 68));
  private static readonly SolidColorBrush MarkerResolvedBrush = CreateFrozenBrush(WpfColor.FromRgb(56, 189, 248));
  private static readonly SolidColorBrush MarkerSkippedBrush = CreateFrozenBrush(WpfColor.FromRgb(148, 163, 184));
  private static readonly SolidColorBrush MarkerBorderBrush = CreateFrozenBrush(WpfColor.FromArgb(210, 255, 255, 255));

  private static readonly SolidColorBrush NormalHintBg = CreateFrozenBrush(WpfColor.FromArgb(20, 255, 255, 255));
  private static readonly SolidColorBrush NormalHintBorder = CreateFrozenBrush(WpfColor.FromArgb(28, 255, 255, 255));
  private static readonly SolidColorBrush NormalHintFg = CreateFrozenBrush(WpfColor.FromRgb(203, 213, 225));
  private static readonly SolidColorBrush PendingHintBg = CreateFrozenBrush(WpfColor.FromArgb(42, 239, 68, 68));
  private static readonly SolidColorBrush PendingHintBorder = CreateFrozenBrush(WpfColor.FromArgb(120, 239, 68, 68));
  private static readonly SolidColorBrush PendingHintFg = CreateFrozenBrush(WpfColor.FromRgb(254, 202, 202));

  private IReadOnlyList<LongScreenshotMarker> _lastMarkers = [];

  public event Action<double>? StitchedPreviewClicked;

  public LongScreenshotPreviewWindow()
  {
    InitializeComponent();
    HintText.Text = LocalizationService.GetString("LongScreenshot_Hint_PreviewIdle", "Green marker means matched, red marker means manual fix needed.");

    MouseLeftButtonDown += (_, e) =>
    {
      if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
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

  protected override void OnClosed(EventArgs e)
  {
    StitchedImage.Source = null;
    MarkerCanvas.Children.Clear();
    _lastMarkers = [];
    base.OnClosed(e);
  }

  public bool PositionNearSelection(WinRect captureRegion, double dpiScaleX, double dpiScaleY)
  {
    const double gapDip = 10;
    var scaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var scaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    var monitorWorkPx = WinFormsScreen.FromRectangle(captureRegion).WorkingArea;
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
      new WpfRect(selection.Right + gapDip, selection.Top, Width, Height),
      new WpfRect(selection.Left - Width - gapDip, selection.Top, Width, Height),
      new WpfRect(selection.Left, selection.Bottom + gapDip, Width, Height),
      new WpfRect(selection.Left, selection.Top - Height - gapDip, Width, Height),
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

    return false;
  }

  public void UpdateProgress(LongScreenshotProgress progress)
  {
    if (progress.StitchedPreview is not null)
    {
      StitchedImage.Source = progress.StitchedPreview;
    }

    UpdatePreviewMetrics(progress.AcceptedFrames, progress.TotalHeightPx);
    RenderMarkers(progress.Markers);

    var isPending = progress.RunState == LongScreenshotRunState.PendingFix;
    ApplyHintStyle(isPending);
    HintText.Text = isPending
      ? LocalizationService.GetString("LongScreenshot_Hint_PreviewPending", "Red marker found. Click red marker or click stitched image to resolve.")
      : LocalizationService.GetString("LongScreenshot_Hint_PreviewIdle", "Green marker means matched, red marker means manual fix needed.");
  }

  public void ShowResult(BitmapSource image, IReadOnlyList<LongScreenshotMarker> markers)
  {
    StitchedImage.Source = image;
    UpdatePreviewMetrics(markers.Count > 0 ? markers.Count + 1 : 1, image.PixelHeight);
    RenderMarkers(markers);
    ApplyHintStyle(isPending: false);
    HintText.Text = LocalizationService.GetString("LongScreenshot_Hint_Done", "Capture finished. You can copy, save, or pin the result.");
  }

  private void UpdatePreviewMetrics(int frames, int totalHeightPx)
  {
    if (frames <= 0 && totalHeightPx <= 0)
    {
      PreviewMetricsBadge.Visibility = Visibility.Collapsed;
      return;
    }

    PreviewMetricsText.Text = string.Format(
      LocalizationService.GetString("LongScreenshot_Metrics", "{0} frames · {1} px"),
      frames,
      totalHeightPx);
    PreviewMetricsBadge.Visibility = Visibility.Visible;
  }

  private void ApplyHintStyle(bool isPending)
  {
    HintContainer.Background = isPending ? PendingHintBg : NormalHintBg;
    HintContainer.BorderBrush = isPending ? PendingHintBorder : NormalHintBorder;
    HintText.Foreground = isPending ? PendingHintFg : NormalHintFg;
  }

  private void MarkerCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
  {
    if (_lastMarkers.Count > 0)
    {
      RenderMarkers(_lastMarkers);
    }
  }

  private void StitchedImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (StitchedImage.ActualHeight <= 1)
    {
      return;
    }

    var pt = e.GetPosition(StitchedImage);
    var ratioY = Math.Clamp(pt.Y / StitchedImage.ActualHeight, 0, 1);
    StitchedPreviewClicked?.Invoke(ratioY);
    e.Handled = true;
  }

  private void RenderMarkers(IReadOnlyList<LongScreenshotMarker> markers)
  {
    _lastMarkers = markers;
    MarkerCanvas.Children.Clear();
    var height = MarkerCanvas.ActualHeight;
    if (height <= 1)
    {
      height = 300;
    }

    var width = MarkerCanvas.ActualWidth > 1 ? MarkerCanvas.ActualWidth : 26;
    const double markerWidth = 18;
    const double markerHeight = 6;
    var left = Math.Max(0, (width - markerWidth) / 2.0);

    foreach (var marker in markers)
    {
      var brush = marker.Status switch
      {
        LongScreenshotMarkerStatus.Matched => MarkerMatchedBrush,
        LongScreenshotMarkerStatus.Failed => MarkerFailedBrush,
        LongScreenshotMarkerStatus.ManuallyResolved => MarkerResolvedBrush,
        _ => MarkerSkippedBrush,
      };

      var y = Math.Clamp(marker.OutputRatioY, 0, 1) * Math.Max(0, height - markerHeight);
      var item = new Border
      {
        Width = markerWidth,
        Height = markerHeight,
        CornerRadius = new CornerRadius(3),
        Background = brush,
        BorderBrush = MarkerBorderBrush,
        BorderThickness = new Thickness(0.8),
        ToolTip = $"#{marker.Index + 1}  MAD {marker.MadPercent:F2}%",
        Cursor = marker.Status == LongScreenshotMarkerStatus.Failed
          ? System.Windows.Input.Cursors.Hand
          : System.Windows.Input.Cursors.Arrow,
        Tag = marker,
      };

      if (marker.Status == LongScreenshotMarkerStatus.Failed)
      {
        item.MouseLeftButtonDown += OnFailedMarkerClicked;
      }

      Canvas.SetLeft(item, left);
      Canvas.SetTop(item, y);
      MarkerCanvas.Children.Add(item);
    }
  }

  private void OnFailedMarkerClicked(object sender, MouseButtonEventArgs e)
  {
    if (sender is not Border { Tag: LongScreenshotMarker marker })
    {
      return;
    }

    StitchedPreviewClicked?.Invoke(marker.OutputRatioY);
    ApplyHintStyle(isPending: false);
    HintText.Text = LocalizationService.GetString("LongScreenshot_Hint_PreviewResolve", "Applied marker position. Continue scrolling if needed.");
    e.Handled = true;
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
    var x = Math.Clamp(candidate.Left, work.Left, Math.Max(work.Left, work.Right - candidate.Width));
    var y = Math.Clamp(candidate.Top, work.Top, Math.Max(work.Top, work.Bottom - candidate.Height));
    return new WpfRect(x, y, candidate.Width, candidate.Height);
  }
}
