using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

using ScreenTranslator.Interop;
using ScreenTranslator.Services;

using Screen = System.Windows.Forms.Screen;
using WpfCursors = System.Windows.Input.Cursors;

namespace ScreenTranslator.Windows;

public partial class OverlayWindow : Window
{
  private readonly Screen _screen;
  private readonly OverlayWindowPresenter _presenter = new();
  private readonly RectangleGeometry _darkOverlayFullRect = new();
  private readonly RectangleGeometry _darkOverlayCutoutRect = new();
  private readonly GeometryGroup _darkOverlayGeometry;
  private bool _dragging;
  private NativeMethods.POINT _startPx;
  private Rectangle _rectPx;
  private DpiScale _dpi;

  public event EventHandler<Rectangle>? SelectionCompleted;
  public event EventHandler? SelectionCancelled;

  public OverlayWindow(Screen screen)
  {
    _screen = screen;
    _darkOverlayGeometry = new GeometryGroup
    {
      FillRule = FillRule.EvenOdd,
      Children =
      {
        _darkOverlayFullRect,
        _darkOverlayCutoutRect,
      },
    };

    InitializeComponent();
    PrepareInitialBoundsBeforeShow();
    Loaded += OnLoaded;
  }

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);

    // Move to the target monitor's exact physical bounds FIRST so Windows resolves the true monitor DPI,
    // and disable Win11 DWM transitions & rounded corners without making a hidden handle visible.
    _presenter.Attach(this, _screen.Bounds, cloakOnAttach: false);
    _dpi = ScreenMetricsService.GetDpiScale(this);
    SyncWindowDipBounds(_dpi);

    SelectionRect.Visibility = Visibility.Collapsed;
    SizeIndicator.Visibility = Visibility.Collapsed;
    DarkOverlay.Visibility = Visibility.Collapsed;
    CaptureEdgeRing.Visibility = Visibility.Visible;
  }

  protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
  {
    base.OnDpiChanged(oldDpi, newDpi);
    _dpi = newDpi;
    SyncWindowDipBounds(newDpi);
    ScreenMetricsService.PositionWindowAtPixelBounds(this, _screen.Bounds, showWindow: IsVisible);
  }

  protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
  {
    _presenter.CloakForHideOrClose();
    base.OnClosing(e);
  }

  protected override void OnClosed(EventArgs e)
  {
    _presenter.Dispose();
    DarkOverlay.Data = null;
    base.OnClosed(e);
  }

  private void OnLoaded(object sender, RoutedEventArgs e)
  {
    Cursor = WpfCursors.Cross;
    CaptureMouse();
    Keyboard.Focus(this);
  }

  protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
  {
    if (e.Key == Key.Escape)
    {
      e.Handled = true;
      try { ReleaseMouseCapture(); } catch { }
      Close();
      SelectionCancelled?.Invoke(this, EventArgs.Empty);
      return;
    }
    base.OnPreviewKeyDown(e);
  }

  protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
  {
    base.OnMouseLeftButtonDown(e);
    _dragging = true;

    NativeMethods.GetCursorPos(out _startPx);
    _rectPx = new Rectangle(_startPx.X, _startPx.Y, 0, 0);
    SelectionHint.Visibility = Visibility.Collapsed;
    CaptureEdgeRing.Visibility = Visibility.Collapsed;
    SelectionRect.Visibility = Visibility.Visible;
    UpdateSelectionVisual();
  }

  protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
  {
    base.OnMouseMove(e);
    if (!_dragging)
      return;

    if (!NativeMethods.GetCursorPos(out var p))
      return;

    // Screen.Bounds.Right/Bottom are exclusive.
    var maxX = _screen.Bounds.Right - 1;
    var maxY = _screen.Bounds.Bottom - 1;

    var x1 = Math.Clamp(_startPx.X, _screen.Bounds.Left, maxX);
    var y1 = Math.Clamp(_startPx.Y, _screen.Bounds.Top, maxY);
    var x2 = Math.Clamp(p.X, _screen.Bounds.Left, maxX);
    var y2 = Math.Clamp(p.Y, _screen.Bounds.Top, maxY);

    var left = Math.Min(x1, x2);
    var top = Math.Min(y1, y2);
    var right = Math.Max(x1, x2);
    var bottom = Math.Max(y1, y2);

    _rectPx = Rectangle.FromLTRB(left, top, right, bottom);
    UpdateSelectionVisual();
  }

  protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
  {
    base.OnMouseLeftButtonUp(e);
    if (!_dragging)
      return;

    _dragging = false;
    ReleaseMouseCapture();

    if (_rectPx.Width < 8 || _rectPx.Height < 8)
    {
      Close();
      SelectionCancelled?.Invoke(this, EventArgs.Empty);
      return;
    }

    var completedRect = _rectPx;
    // Close and flush DWM before firing SelectionCompleted so OCR captures clean desktop pixels
    // without the selection outline or dim mask.
    Close();
    try
    {
      _ = NativeMethods.DwmFlush();
    }
    catch
    {
      // Best-effort flush.
    }

    SelectionCompleted?.Invoke(this, completedRect);
  }

  private void PrepareInitialBoundsBeforeShow()
  {
    _dpi = ScreenMetricsService.GetDpiScaleForBounds(_screen.Bounds, 1.0, 1.0);
    SyncWindowDipBounds(_dpi);
  }

  private void SyncWindowDipBounds(DpiScale dpi)
  {
    var scaleX = double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    var scaleY = double.IsFinite(dpi.DpiScaleY) && dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
    var bounds = _screen.Bounds;

    Left = bounds.Left / scaleX;
    Top = bounds.Top / scaleY;
    Width = Math.Max(1, bounds.Width / scaleX);
    Height = Math.Max(1, bounds.Height / scaleY);
  }

  private void UpdateSelectionVisual()
  {
    var leftDip = (_rectPx.Left - _screen.Bounds.Left) / _dpi.DpiScaleX;
    var topDip = (_rectPx.Top - _screen.Bounds.Top) / _dpi.DpiScaleY;
    var widthDip = Math.Max(0, _rectPx.Width / _dpi.DpiScaleX);
    var heightDip = Math.Max(0, _rectPx.Height / _dpi.DpiScaleY);

    Canvas.SetLeft(SelectionRect, leftDip);
    Canvas.SetTop(SelectionRect, topDip);
    SelectionRect.Width = widthDip;
    SelectionRect.Height = heightDip;

    var overlayBounds = new Rect(0, 0, Math.Max(0, Width), Math.Max(0, Height));
    var cutout = ScreenshotOverlayWindow.CalculateClampedCutoutRect(
      overlayBounds,
      new Rect(leftDip, topDip, widthDip, heightDip));
    if (cutout.IsEmpty)
    {
      DarkOverlay.Visibility = Visibility.Collapsed;
      SizeIndicator.Visibility = Visibility.Collapsed;
      return;
    }

    _darkOverlayFullRect.Rect = overlayBounds;
    _darkOverlayCutoutRect.Rect = cutout;
    if (!ReferenceEquals(DarkOverlay.Data, _darkOverlayGeometry))
    {
      DarkOverlay.Data = _darkOverlayGeometry;
    }

    DarkOverlay.Visibility = Visibility.Visible;
    SizeText.Text = $"{_rectPx.Width} x {_rectPx.Height}";
    SizeIndicator.Visibility = Visibility.Visible;
    Canvas.SetLeft(SizeIndicator, leftDip);
    Canvas.SetTop(SizeIndicator, topDip > 30 ? topDip - 28 : topDip + 8);
  }
}
