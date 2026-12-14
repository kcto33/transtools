using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using WinRect = System.Drawing.Rectangle;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfCursor = System.Windows.Input.Cursor;
using WpfCursors = System.Windows.Input.Cursors;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfSaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfSize = System.Windows.Size;

namespace ScreenTranslator.Windows;

public sealed partial class FreeformScreenshotWindow : Window, IScreenshotFreeformWindow
{
  internal sealed record EditModeState(
    bool IsEditMode,
    bool IsAnnotating,
    ScreenshotAnnotationSession? AnnotationSession);

  internal sealed record PixelBounds(int X, int Y, int Width, int Height);

  private const double BrushPreviewThickness = 3;
  private const double RectanglePreviewThickness = 3;
  private const double MosaicSizeMultiplier = 4.0;

  private static readonly SolidColorBrush ActiveToolBackground = CreateFrozenBrush(WpfColor.FromArgb(62, 14, 165, 233));
  private static readonly SolidColorBrush ActiveToolBorder = CreateFrozenBrush(WpfColor.FromArgb(165, 56, 189, 248));
  private static readonly SolidColorBrush ActiveToolForeground = CreateFrozenBrush(WpfColor.FromRgb(56, 189, 248));
  private static readonly SolidColorBrush DefaultToolForeground = CreateFrozenBrush(WpfColor.FromRgb(229, 231, 235));
  private static readonly SolidColorBrush ColorUnselectedBorder = CreateFrozenBrush(WpfColor.FromArgb(85, 255, 255, 255));
  private static readonly SolidColorBrush MosaicPreviewBrush = CreateFrozenBrush(WpfColor.FromRgb(245, 158, 11));
  private static readonly SolidColorBrush OcrFeedbackSuccessBrush = CreateFrozenBrush(WpfColor.FromRgb(52, 211, 153));
  private static readonly SolidColorBrush OcrFeedbackWarningBrush = CreateFrozenBrush(WpfColor.FromRgb(251, 191, 36));
  private static readonly SolidColorBrush OcrFeedbackHintBrush = CreateFrozenBrush(WpfColor.FromRgb(148, 163, 184));

  private readonly AppSettings _settings;
  private readonly SharedAccessService? _sharedAccess;
  private readonly Action<BitmapSource, WinRect, double, double> _onPinRequested;
  private readonly Action<string, WinRect>? _onOcrTranslateRequested;
  private readonly Action<string, WinRect>? _onOcrLookupRequested;

  private readonly List<WpfPoint> _pathPoints = new();
  private readonly List<WpfPoint> _annotationPoints = new();
  private readonly OverlayWindowPresenter _presenter = new();
  private bool _isDrawing;
  private bool _isEditMode;
  private bool _isAnnotating;
  private bool _isDraggingAnnotation;
  private int _draggedAnnotationIndex = -1;
  private int _selectedAnnotationIndex = -1;
  private int _editingTextAnnotationIndex = -1;
  private WpfPoint _lastAnnotationDragImagePoint;
  private bool _isSyncingAnnotationToolbar;
  private bool _isDraggingToolbar;
  private WpfPoint _toolbarDragStartPoint;
  private WpfPoint _toolbarDragStartPosition;
  private WpfPoint? _manualToolbarPosition;
  private bool _isDraggingOcrPanel;
  private WpfPoint _ocrPanelDragStartPoint;
  private WpfPoint _ocrPanelDragStartPosition;
  private WpfPoint? _manualOcrPanelPosition;
  private CancellationTokenSource? _ocrCts;
  private BitmapSource? _capturedScreen;
  private BitmapSource? _selectedImage;
  private ScreenshotAnnotationSession? _annotationSession;
  private readonly WinRect? _explicitTargetBoundsPx;
  private WinRect _virtualScreenPx;
  private double _dpiScaleX = 1.0;
  private double _dpiScaleY = 1.0;
  private bool _isClosed;
  private bool _isSyncingOverlayBounds;
  private bool _isRunningOcr;
  private bool _useAiOcr;
  private PathGeometry? _completedGeometry;
  private Rect _boundingRect;

  public FreeformScreenshotWindow(
    AppSettings settings,
    Action<BitmapSource, WinRect, double, double> onPinRequested,
    BitmapSource? initialCapturedScreen = null)
    : this(settings, onPinRequested, initialCapturedScreen, sharedAccess: null)
  {
  }

  internal FreeformScreenshotWindow(
    AppSettings settings,
    Action<BitmapSource, WinRect, double, double> onPinRequested,
    BitmapSource? initialCapturedScreen,
    SharedAccessService? sharedAccess,
    Action<string, WinRect>? onOcrTranslateRequested = null,
    Action<string, WinRect>? onOcrLookupRequested = null,
    WinRect? targetBoundsPx = null)
  {
    _settings = settings;
    _sharedAccess = sharedAccess;
    _useAiOcr = !RapidOcrModelManager.Default.IsReady && QwenLookupClient.CanUseVisionOcr(settings, sharedAccess);
    _onPinRequested = onPinRequested;
    _onOcrTranslateRequested = onOcrTranslateRequested;
    _onOcrLookupRequested = onOcrLookupRequested;
    _capturedScreen = initialCapturedScreen;
    _explicitTargetBoundsPx = targetBoundsPx;
    InitializeComponent();

    ApplyOverlayLayout();
    UpdateDarkOverlay(null);

    Loaded += OnLoaded;
    MouseLeftButtonDown += OnMouseLeftButtonDown;
    MouseMove += OnMouseMove;
    MouseLeftButtonUp += OnMouseLeftButtonUp;
    MouseDown += OnMouseDown;
    KeyDown += OnKeyDown;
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
    var targetBoundsPx = ResolveOverlayTargetBoundsPx();
    _presenter.Attach(this, targetBoundsPx, cloakOnAttach: true);
    ApplyOverlayLayout();
    UpdateDarkOverlay(null);
  }

  private void OnLoaded(object sender, RoutedEventArgs e)
  {
    _virtualScreenPx = ResolveOverlayTargetBoundsPx();
    if (_capturedScreen is null)
    {
      var hiddenForCapture = false;
      if (IsVisible)
      {
        hiddenForCapture = true;
        _presenter.CloakForHideOrClose();
        Hide();
      }

      try
      {
        _capturedScreen = CaptureAllScreensBitmapSource(_virtualScreenPx);
      }
      finally
      {
        if (hiddenForCapture && !_isClosed)
        {
          ApplyOverlayLayout();
          UpdateDarkOverlay(null);
          Show();
        }
      }
    }

    ApplyOverlayLayout();
    UpdateDarkOverlay(null);

    Focus();
    Cursor = WpfCursors.Pen;
  }

  protected override void OnContentRendered(EventArgs e)
  {
    base.OnContentRendered(e);
    _presenter.ScheduleRevealAfterFirstFrame();
  }

  protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
  {
    _presenter.CloakForHideOrClose();
    base.OnClosing(e);
  }

  protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
  {
    base.OnDpiChanged(oldDpi, newDpi);
    if (_isClosed || !IsVisible || _isSyncingOverlayBounds)
    {
      return;
    }

    ApplyOverlayLayout(newDpi);
    UpdateDarkOverlay(_completedGeometry);
  }

  protected override void OnClosed(EventArgs e)
  {
    _isClosed = true;
    _presenter.Dispose();
    _ocrCts?.Cancel();
    _ocrCts?.Dispose();
    _ocrCts = null;
    var hadCapturedScreen = _capturedScreen is not null;
    _capturedScreen = null;
    _selectedImage = null;
    _annotationSession?.ClearAnnotations();
    _annotationSession = null;
    BackgroundImage.Source = null;
    SelectedImagePreview.Source = null;
    DarkOverlay.Data = null;
    base.OnClosed(e);
    if (hadCapturedScreen)
    {
      MemoryReclaimService.ScheduleReclaim();
    }
  }

  internal static Rect CalculateOverlayBoundsDip(WinRect virtualScreenPx, double dpiScaleX, double dpiScaleY)
  {
    var safeDpiX = double.IsFinite(dpiScaleX) && dpiScaleX > 0 ? dpiScaleX : 1.0;
    var safeDpiY = double.IsFinite(dpiScaleY) && dpiScaleY > 0 ? dpiScaleY : 1.0;
    return new Rect(
      virtualScreenPx.Left / safeDpiX,
      virtualScreenPx.Top / safeDpiY,
      Math.Max(1, virtualScreenPx.Width / safeDpiX),
      Math.Max(1, virtualScreenPx.Height / safeDpiY));
  }

  private void ApplyOverlayLayout(DpiScale? explicitDpi = null)
  {
    if (_isSyncingOverlayBounds || _isClosed)
    {
      return;
    }

    _isSyncingOverlayBounds = true;
    try
    {
      _virtualScreenPx = ResolveOverlayTargetBoundsPx();
      var hasHandle = new WindowInteropHelper(this).Handle != IntPtr.Zero;
      if (hasHandle)
      {
        ScreenMetricsService.PositionWindowAtPixelBounds(this, _virtualScreenPx, showWindow: IsVisible);
      }

      var dpi = explicitDpi ?? GetActiveOverlayDpiScale(_virtualScreenPx);
      _dpiScaleX = dpi.DpiScaleX;
      _dpiScaleY = dpi.DpiScaleY;

      var boundsDip = CalculateOverlayBoundsDip(_virtualScreenPx, _dpiScaleX, _dpiScaleY);
      Width = boundsDip.Width;
      Height = boundsDip.Height;

      if (hasHandle)
      {
        ScreenMetricsService.PositionWindowAtPixelBounds(this, _virtualScreenPx, showWindow: IsVisible);
      }
      else
      {
        Left = boundsDip.Left;
        Top = boundsDip.Top;
      }

      BackgroundImage.Source = _capturedScreen;
      BackgroundImage.Width = boundsDip.Width;
      BackgroundImage.Height = boundsDip.Height;
    }
    finally
    {
      _isSyncingOverlayBounds = false;
    }
  }

  private WinRect ResolveOverlayTargetBoundsPx()
  {
    return _explicitTargetBoundsPx is { Width: > 0, Height: > 0 } explicitBounds
      ? explicitBounds
      : ScreenMetricsService.GetOverlayTargetBoundsPx();
  }

  private DpiScale GetActiveOverlayDpiScale(WinRect virtualScreenPx)
  {
    DpiScale? renderDpi = null;
    var source = PresentationSource.FromVisual(this);
    if (source?.CompositionTarget is { } target)
    {
      var m11 = target.TransformToDevice.M11;
      var m22 = target.TransformToDevice.M22;
      if (double.IsFinite(m11) && m11 > 0 && double.IsFinite(m22) && m22 > 0)
      {
        renderDpi = new DpiScale(m11, m22);
      }
    }

    if (renderDpi is null)
    {
      var windowDpi = ScreenMetricsService.GetDpiScale(this, 0, 0);
      if (windowDpi.DpiScaleX > 0 && windowDpi.DpiScaleY > 0)
      {
        renderDpi = windowDpi;
      }
    }

    var boundsDpi = ScreenMetricsService.GetDpiScaleForBounds(virtualScreenPx, _dpiScaleX, _dpiScaleY);
    return ScreenshotOverlayWindow.ResolveOverlayDpiScale(renderDpi, boundsDpi);
  }

  private static BitmapSource CaptureAllScreensBitmapSource(WinRect virtualScreenPx)
  {
    return ScreenCaptureService.CaptureRegion(virtualScreenPx);
  }

  internal static BitmapSource ConvertToBitmapSource(System.Drawing.Bitmap bitmap)
  {
    const double ScreenCaptureDpi = 96.0;
    var bitmapData = bitmap.LockBits(
      new WinRect(0, 0, bitmap.Width, bitmap.Height),
      System.Drawing.Imaging.ImageLockMode.ReadOnly,
      bitmap.PixelFormat);

    try
    {
      var bitmapSource = BitmapSource.Create(
        bitmapData.Width,
        bitmapData.Height,
        ScreenCaptureDpi,
        ScreenCaptureDpi,
        PixelFormats.Bgra32,
        null,
        bitmapData.Scan0,
        bitmapData.Stride * bitmapData.Height,
        bitmapData.Stride);

      bitmapSource.Freeze();
      return bitmapSource;
    }
    finally
    {
      bitmap.UnlockBits(bitmapData);
    }
  }

  private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (ToolbarContainer.Visibility == Visibility.Visible &&
        IsDescendant(ToolbarContainer, e.OriginalSource as DependencyObject))
    {
      return;
    }

    if (OcrResultPanel.Visibility == Visibility.Visible &&
        IsDescendant(OcrResultPanel, e.OriginalSource as DependencyObject))
    {
      return;
    }

    if (_isEditMode)
    {
      var originalSource = e.OriginalSource as DependencyObject;
      var isTextBoxVisible = AnnotationTextBox.Visibility == Visibility.Visible;
      var isTextBoxClick = isTextBoxVisible && IsDescendant(AnnotationTextBox, originalSource);
      if (isTextBoxClick)
      {
        return;
      }

      if (isTextBoxVisible)
      {
        CommitTextAnnotation();
      }

      var isWithinEditSurface = IsDescendant(EditSurface, originalSource);
      var windowPoint = e.GetPosition(this);
      if (_annotationSession is null || !isWithinEditSurface || !IsWithinEditableMask(windowPoint))
      {
        ClearSelectedAnnotation();
        return;
      }

      if (_annotationSession.ActiveTool == ScreenshotAnnotationTool.None)
      {
        if (e.ClickCount == 2)
        {
          if (TryBeginTextAnnotationReEdit(windowPoint))
          {
            return;
          }

          CopySelection();
          Close();
          return;
        }

        if (TryBeginAnnotationDrag(windowPoint))
        {
          return;
        }

        ClearSelectedAnnotation();
        return;
      }

      ClearSelectedAnnotation();

      if (_annotationSession.ActiveTool == ScreenshotAnnotationTool.Text)
      {
        BeginTextAnnotation(windowPoint);
        return;
      }

      BeginAnnotation(windowPoint);
      return;
    }

    _isDrawing = true;
    _pathPoints.Clear();

    var point = e.GetPosition(this);
    _pathPoints.Add(point);

    HintBorder.Visibility = Visibility.Collapsed;
    CaptureEdgeRing.Visibility = Visibility.Collapsed;
    CaptureMouse();

    UpdateFreeformPath();
  }

  private void ToolbarGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (!_isEditMode || ToolbarContainer.Visibility != Visibility.Visible)
    {
      return;
    }

    _isDraggingToolbar = true;
    _toolbarDragStartPoint = e.GetPosition(DrawingCanvas);
    var currentLeft = Canvas.GetLeft(ToolbarContainer);
    var currentTop = Canvas.GetTop(ToolbarContainer);
    _toolbarDragStartPosition = new WpfPoint(
      double.IsNaN(currentLeft) ? 0 : currentLeft,
      double.IsNaN(currentTop) ? 0 : currentTop);
    CaptureMouse();
    e.Handled = true;
  }

  private void OcrPanelHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (OcrResultPanel.Visibility != Visibility.Visible)
    {
      return;
    }

    if (e.OriginalSource is DependencyObject source &&
        (IsDescendant(BtnOcrDownloadModel, source) || IsDescendant(BtnOcrMode, source) || IsDescendant(BtnOcrReExtract, source) || IsDescendant(BtnOcrClose, source)))
    {
      return;
    }

    _isDraggingOcrPanel = true;
    _ocrPanelDragStartPoint = e.GetPosition(DrawingCanvas);
    var currentLeft = Canvas.GetLeft(OcrResultPanel);
    var currentTop = Canvas.GetTop(OcrResultPanel);
    _ocrPanelDragStartPosition = new WpfPoint(
      double.IsNaN(currentLeft) ? 0 : currentLeft,
      double.IsNaN(currentTop) ? 0 : currentTop);
    CaptureMouse();
    e.Handled = true;
  }

  private void OnMouseMove(object sender, WpfMouseEventArgs e)
  {
    if (_isDraggingOcrPanel)
    {
      var current = e.GetPosition(DrawingCanvas);
      var delta = current - _ocrPanelDragStartPoint;
      OcrResultPanel.Measure(new WpfSize(OcrResultPanel.Width, double.PositiveInfinity));
      var size = new WpfSize(
        OcrResultPanel.Width > 0 ? OcrResultPanel.Width : OcrResultPanel.DesiredSize.Width,
        Math.Max(180, OcrResultPanel.DesiredSize.Height));
      var clampedX = Math.Clamp(_ocrPanelDragStartPosition.X + delta.X, 8, Math.Max(8, Width - size.Width - 8));
      var clampedY = Math.Clamp(_ocrPanelDragStartPosition.Y + delta.Y, 8, Math.Max(8, Height - size.Height - 8));
      _manualOcrPanelPosition = new WpfPoint(clampedX, clampedY);
      Canvas.SetLeft(OcrResultPanel, clampedX);
      Canvas.SetTop(OcrResultPanel, clampedY);
      return;
    }

    if (_isDraggingToolbar)
    {
      var current = e.GetPosition(DrawingCanvas);
      var delta = current - _toolbarDragStartPoint;
      ToolbarContainer.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
      var size = ToolbarContainer.DesiredSize;
      var clampedX = Math.Clamp(_toolbarDragStartPosition.X + delta.X, 8, Math.Max(8, Width - size.Width - 8));
      var clampedY = Math.Clamp(_toolbarDragStartPosition.Y + delta.Y, 8, Math.Max(8, Height - size.Height - 8));
      _manualToolbarPosition = new WpfPoint(clampedX, clampedY);
      Canvas.SetLeft(ToolbarContainer, clampedX);
      Canvas.SetTop(ToolbarContainer, clampedY);
      return;
    }

    if (_isDraggingAnnotation)
    {
      UpdateAnnotationDrag(e.GetPosition(this));
      return;
    }

    if (_isAnnotating)
    {
      UpdateAnnotationPreview(e.GetPosition(this));
      return;
    }

    if (!_isDrawing)
    {
      return;
    }

    var point = e.GetPosition(this);
    if (_pathPoints.Count == 0 || (point - _pathPoints[^1]).Length > 3)
    {
      _pathPoints.Add(point);
      UpdateFreeformPath();
    }
  }

  private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
  {
    if (_isDraggingOcrPanel)
    {
      _isDraggingOcrPanel = false;
      ReleaseMouseCapture();
      return;
    }

    if (_isDraggingToolbar)
    {
      _isDraggingToolbar = false;
      ReleaseMouseCapture();
      return;
    }

    if (_isDraggingAnnotation)
    {
      EndAnnotationDrag();
      return;
    }

    if (_isAnnotating)
    {
      CommitAnnotation(e.GetPosition(this));
      return;
    }

    if (!_isDrawing)
    {
      return;
    }

    _isDrawing = false;
    ReleaseMouseCapture();

    if (_pathPoints.Count < 3)
    {
      _pathPoints.Clear();
      UpdateFreeformPath();
      HintBorder.Visibility = Visibility.Visible;
      CaptureEdgeRing.Visibility = Visibility.Visible;
      return;
    }

    _pathPoints.Add(_pathPoints[0]);
    UpdateFreeformPath();

    var figure = new PathFigure { StartPoint = _pathPoints[0], IsClosed = true, IsFilled = true };
    for (var index = 1; index < _pathPoints.Count; index++)
    {
      figure.Segments.Add(new LineSegment(_pathPoints[index], true));
    }

    _completedGeometry = new PathGeometry(new[] { figure });
    _boundingRect = _completedGeometry.Bounds;
    UpdateDarkOverlay(_completedGeometry);

    EnterEditMode();
  }

  private void OnMouseDown(object sender, MouseButtonEventArgs e)
  {
    if (e.ChangedButton == MouseButton.Middle && _isEditMode)
    {
      PinSelection();
      return;
    }

    if (e.ChangedButton == MouseButton.Right)
    {
      if (OcrResultPanel.Visibility == Visibility.Visible &&
          IsDescendant(OcrResultPanel, e.OriginalSource as DependencyObject))
      {
        return;
      }

      if (AnnotationTextBox.Visibility == Visibility.Visible)
      {
        CancelTextAnnotation();
        Focus();
        return;
      }

      if (OcrResultPanel.Visibility == Visibility.Visible)
      {
        CloseOcrPanel();
        return;
      }

      if (HasSelectedAnnotation())
      {
        ClearSelectedAnnotation();
        return;
      }

      if (_isEditMode && _annotationSession?.ActiveTool != ScreenshotAnnotationTool.None)
      {
        SetActiveAnnotationTool(ScreenshotAnnotationTool.None);
        return;
      }

      if (_isEditMode)
      {
        ResetSelection();
        return;
      }

      Close();
    }
  }

  private void OnKeyDown(object sender, WpfKeyEventArgs e)
  {
    if (AnnotationTextBox.IsKeyboardFocusWithin)
    {
      return;
    }

    if (OcrResultTextBox.IsKeyboardFocusWithin)
    {
      if (e.Key == Key.Escape)
      {
        e.Handled = true;
        CloseOcrPanel();
      }

      return;
    }

    if (ScreenshotOverlayWindow.ShouldTriggerOcrShortcut(e.Key, Keyboard.Modifiers, _isEditMode))
    {
      e.Handled = true;
      TriggerOcrAndShowPanel();
      return;
    }

    if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _isEditMode)
    {
      e.Handled = true;
      CopySelection();
      Close();
      return;
    }

    if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _isEditMode)
    {
      e.Handled = true;
      if (SaveSelection())
      {
        Close();
      }
      return;
    }

    if ((e.Key == Key.Delete || e.Key == Key.Back) && HasSelectedAnnotation())
    {
      e.Handled = true;
      DeleteSelectedAnnotation();
      return;
    }

    if (e.Key == Key.Enter && _isEditMode)
    {
      e.Handled = true;
      CopySelection();
      Close();
      return;
    }

    if (e.Key == Key.Escape)
    {
      e.Handled = true;
      if (AnnotationTextBox.Visibility == Visibility.Visible)
      {
        CancelTextAnnotation();
        Focus();
      }
      else if (OcrResultPanel.Visibility == Visibility.Visible)
      {
        CloseOcrPanel();
      }
      else if (HasSelectedAnnotation())
      {
        ClearSelectedAnnotation();
      }
      else if (_isEditMode && _annotationSession?.ActiveTool != ScreenshotAnnotationTool.None)
      {
        SetActiveAnnotationTool(ScreenshotAnnotationTool.None);
      }
      else
      {
        Close();
      }
    }
  }

  private void UpdateFreeformPath()
  {
    if (_pathPoints.Count < 2)
    {
      FreeformPath.Data = null;
      return;
    }

    var figure = new PathFigure { StartPoint = _pathPoints[0] };
    for (var index = 1; index < _pathPoints.Count; index++)
    {
      figure.Segments.Add(new LineSegment(_pathPoints[index], true));
    }

    FreeformPath.Data = new PathGeometry(new[] { figure });
  }

  private void UpdateDarkOverlay(PathGeometry? selection)
  {
    if (selection is null)
    {
      DarkOverlay.Data = null;
      DarkOverlay.Visibility = Visibility.Collapsed;
      CaptureEdgeRing.Visibility = _isDrawing ? Visibility.Collapsed : Visibility.Visible;
      return;
    }

    var fullRect = new RectangleGeometry(new Rect(0, 0, Width, Height));
    DarkOverlay.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, selection);
    DarkOverlay.Visibility = Visibility.Visible;
    CaptureEdgeRing.Visibility = Visibility.Collapsed;
  }

  private void ShowToolbar()
  {
    ToolbarContainer.Visibility = Visibility.Visible;
    PositionToolbar();
  }

  private void PositionToolbar()
  {
    if (ToolbarContainer.Visibility != Visibility.Visible || _boundingRect.IsEmpty)
    {
      return;
    }

    ToolbarContainer.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
    var toolbarSize = ToolbarContainer.DesiredSize;
    var overlaySize = new WpfSize(
      Width > 0 ? Width : ActualWidth,
      Height > 0 ? Height : ActualHeight);

    if (_manualToolbarPosition is { } manualPos)
    {
      Grid.SetRow(Toolbar, 0);
      Grid.SetRow(AnnotationStyleBar, 1);
      AnnotationStyleBar.Margin = new Thickness(0, 6, 0, 0);
      Canvas.SetLeft(ToolbarContainer, Math.Clamp(manualPos.X, 8, Math.Max(8, overlaySize.Width - toolbarSize.Width - 8)));
      Canvas.SetTop(ToolbarContainer, Math.Clamp(manualPos.Y, 8, Math.Max(8, overlaySize.Height - toolbarSize.Height - 8)));
      return;
    }

    var (position, placeAbove) = ScreenshotOverlayWindow.CalculateToolbarPosition(_boundingRect, toolbarSize, overlaySize);
    Grid.SetRow(Toolbar, placeAbove ? 1 : 0);
    Grid.SetRow(AnnotationStyleBar, placeAbove ? 0 : 1);
    AnnotationStyleBar.Margin = placeAbove ? new Thickness(0, 0, 0, 6) : new Thickness(0, 6, 0, 0);
    Canvas.SetLeft(ToolbarContainer, position.X);
    Canvas.SetTop(ToolbarContainer, position.Y);
  }

  internal static BitmapSource GetOutputImage(BitmapSource baseImage, ScreenshotAnnotationSession? session)
  {
    return session is null
      ? baseImage
      : ScreenshotAnnotationRenderer.RenderComposite(baseImage, session);
  }

  internal static IReadOnlyList<WpfColor> GetAnnotationColorPalette()
  {
    return
    [
      Colors.DeepSkyBlue,
      Colors.Red,
      Colors.Orange,
      Colors.Yellow,
      Colors.LimeGreen,
      Colors.White,
      Colors.Black,
      Colors.MediumPurple,
    ];
  }

  internal static EditModeState CreateEditModeState(
    PathGeometry completedGeometry,
    Rect boundingRect,
    double dpiScaleX,
    double dpiScaleY)
  {
    var pixelBounds = GetPixelBounds(boundingRect, dpiScaleX, dpiScaleY);
    var annotationSession = new ScreenshotAnnotationSession(
      new WpfSize(pixelBounds.Width, pixelBounds.Height),
      CreateLocalMaskGeometry(
        completedGeometry,
        boundingRect,
        pixelBounds.Width / Math.Max(1, boundingRect.Width),
        pixelBounds.Height / Math.Max(1, boundingRect.Height)));
    annotationSession.SetActiveTool(ScreenshotAnnotationTool.None);

    return new EditModeState(
      IsEditMode: true,
      IsAnnotating: false,
      AnnotationSession: annotationSession);
  }

  internal static EditModeState ResetEditModeState()
  {
    return new EditModeState(
      IsEditMode: false,
      IsAnnotating: false,
      AnnotationSession: null);
  }

  internal static DpiScale CreateSelectionDpiScale(
    PixelBounds pixelBounds,
    Rect boundingRectDip,
    double fallbackDpiScaleX,
    double fallbackDpiScaleY)
  {
    var safeFallbackX = fallbackDpiScaleX <= 0 ? 1.0 : fallbackDpiScaleX;
    var safeFallbackY = fallbackDpiScaleY <= 0 ? 1.0 : fallbackDpiScaleY;
    var scaleX = boundingRectDip.Width > 0
      ? pixelBounds.Width / boundingRectDip.Width
      : safeFallbackX;
    var scaleY = boundingRectDip.Height > 0
      ? pixelBounds.Height / boundingRectDip.Height
      : safeFallbackY;

    return new DpiScale(
      scaleX > 0 ? scaleX : safeFallbackX,
      scaleY > 0 ? scaleY : safeFallbackY);
  }

  private BitmapSource? CropFreeformSelection()
  {
    if (_capturedScreen == null || _completedGeometry == null)
    {
      return null;
    }

    var pixelBounds = GetPixelBounds(_boundingRect, _dpiScaleX, _dpiScaleY);
    var cropX = pixelBounds.X;
    var cropY = pixelBounds.Y;
    var cropWidth = pixelBounds.Width;
    var cropHeight = pixelBounds.Height;

    cropX = Math.Max(0, cropX);
    cropY = Math.Max(0, cropY);
    cropWidth = Math.Min(cropWidth, _capturedScreen.PixelWidth - cropX);
    cropHeight = Math.Min(cropHeight, _capturedScreen.PixelHeight - cropY);

    if (cropWidth <= 0 || cropHeight <= 0)
    {
      return null;
    }

    var croppedBitmap = new CroppedBitmap(_capturedScreen, new Int32Rect(cropX, cropY, cropWidth, cropHeight));
    return RenderFreeformSelection(croppedBitmap, _completedGeometry, _boundingRect, pixelBounds);
  }

  private BitmapSource? GetCurrentOutputImage()
  {
    var cropped = CropFreeformSelection();
    if (cropped == null)
    {
      return null;
    }

    _selectedImage = cropped;
    return GetOutputImage(cropped, _annotationSession);
  }

  private WinRect GetPhysicalBoundingRect()
  {
    var pixelBounds = GetPixelBounds(_boundingRect, _dpiScaleX, _dpiScaleY);

    return new WinRect(
      _virtualScreenPx.Left + pixelBounds.X,
      _virtualScreenPx.Top + pixelBounds.Y,
      pixelBounds.Width,
      pixelBounds.Height);
  }

  private void BtnPin_Click(object sender, RoutedEventArgs e)
  {
    PinSelection();
  }

  private void BtnOcr_Click(object sender, RoutedEventArgs e)
  {
    if (OcrResultPanel.Visibility == Visibility.Visible && !_isRunningOcr)
    {
      CloseOcrPanel();
      return;
    }

    TriggerOcrAndShowPanel();
  }

  private void BtnOcrReExtract_Click(object sender, RoutedEventArgs e)
  {
    TriggerOcrAndShowPanel();
  }

  private void BtnOcrMode_Click(object sender, RoutedEventArgs e)
  {
    if (!QwenLookupClient.CanUseVisionOcr(_settings, _sharedAccess))
    {
      return;
    }

    _useAiOcr = !_useAiOcr;
    UpdateOcrModeButtonState();
    TriggerOcrAndShowPanel();
  }

  private async void BtnOcrDownloadModel_Click(object sender, RoutedEventArgs e)
  {
    if (_isClosed)
    {
      return;
    }

    _ocrCts?.Cancel();
    _ocrCts?.Dispose();
    var cts = new CancellationTokenSource();
    _ocrCts = cts;

    BtnOcrDownloadModel.IsEnabled = false;
    BtnOcrReExtract.IsEnabled = false;
    var progress = new Progress<RapidOcrDownloadProgress>(p =>
    {
      if (_isClosed || cts.IsCancellationRequested)
        return;

      var percent = (int)Math.Round(Math.Clamp(p.ProgressFraction, 0, 1) * 100);
      OcrFeedbackText.Text = string.Format(
        LocalizationService.GetString("Screenshot_OcrPanel_DownloadingModel", "Downloading PP-OCRv5 ({0}%)..."),
        percent);
      OcrFeedbackText.Foreground = ActiveToolForeground;
    });

    try
    {
      await RapidOcrModelManager.Default.EnsureDownloadedAsync(progress, cts.Token);
      if (_isClosed || cts.IsCancellationRequested)
        return;

      RapidOcrEngineService.Shared.ResetEngine();
      _useAiOcr = false;
      UpdateOcrModeButtonState();
      TriggerOcrAndShowPanel();
    }
    catch (OperationCanceledException)
    {
      // Cancelled by closing panel or starting a new extraction.
    }
    catch
    {
      if (!_isClosed)
      {
        BtnOcrDownloadModel.IsEnabled = true;
        BtnOcrReExtract.IsEnabled = true;
        OcrFeedbackText.Text = LocalizationService.GetString("Screenshot_OcrPanel_DownloadFailed", "Model download failed. Check network.");
        OcrFeedbackText.Foreground = OcrFeedbackWarningBrush;
      }
    }
  }

  private void UpdateOcrModeButtonState()
  {
    var rapidReady = RapidOcrModelManager.Default.IsReady;
    BtnOcrDownloadModel.Visibility = rapidReady ? Visibility.Collapsed : Visibility.Visible;
    BtnOcrDownloadModel.IsEnabled = !rapidReady;

    var aiAvailable = QwenLookupClient.CanUseVisionOcr(_settings, _sharedAccess);
    BtnOcrMode.Visibility = aiAvailable ? Visibility.Visible : Visibility.Collapsed;
    if (!aiAvailable)
    {
      return;
    }

    BtnOcrModeText.Text = _useAiOcr
      ? LocalizationService.GetString("Screenshot_OcrPanel_ModeAi", "AI")
      : rapidReady
        ? "PP-OCRv5"
        : LocalizationService.GetString("Screenshot_OcrPanel_ModeLocal", "Local");
    ApplyToolButtonState(BtnOcrMode, _useAiOcr);
  }

  private void BtnOcrClose_Click(object sender, RoutedEventArgs e)
  {
    CloseOcrPanel();
  }

  private async void BtnOcrCopy_Click(object sender, RoutedEventArgs e)
  {
    var hasSelection = OcrResultTextBox.SelectionLength > 0;
    var textToCopy = hasSelection ? OcrResultTextBox.SelectedText : OcrResultTextBox.Text;
    if (string.IsNullOrWhiteSpace(textToCopy))
    {
      return;
    }

    if (!await ClipboardThread.TrySetTextAsync(textToCopy))
    {
      try { WpfClipboard.SetText(textToCopy); } catch { }
    }

    if (_isClosed)
    {
      return;
    }

    var copiedMessage = hasSelection
      ? LocalizationService.GetString("Screenshot_OcrPanel_CopiedSelected", "Selected text copied")
      : LocalizationService.GetString("Screenshot_OcrPanel_Copied", "Copied");
    OcrFeedbackText.Text = $"✓ {copiedMessage}";
    OcrFeedbackText.Foreground = OcrFeedbackSuccessBrush;
    await Task.Delay(1800);
    if (!_isClosed && OcrResultPanel.Visibility == Visibility.Visible && OcrFeedbackText.Text == $"✓ {copiedMessage}")
    {
      ResetOcrFeedbackHint();
    }
  }

  private void OcrResultTextBox_SelectionChanged(object sender, RoutedEventArgs e)
  {
    UpdateOcrCopyButtonState();
  }

  private void OcrResultTextBox_TextChanged(object sender, TextChangedEventArgs e)
  {
    UpdateOcrStats();
    UpdateOcrCopyButtonState();
  }

  private async void TriggerOcrAndShowPanel()
  {
    if (_isClosed)
    {
      return;
    }

    CommitTextAnnotation();
    var output = GetCurrentOutputImage();
    if (output is null)
    {
      return;
    }

    _ocrCts?.Cancel();
    _ocrCts?.Dispose();
    var cts = new CancellationTokenSource();
    _ocrCts = cts;

    _isRunningOcr = true;
    BtnOcrReExtract.IsEnabled = false;
    BtnOcrCopy.IsEnabled = false;
    ApplyToolButtonState(BtnOcr, true);
    UpdateOcrModeButtonState();

    var aiAvailable = QwenLookupClient.CanUseVisionOcr(_settings, _sharedAccess);
    var runAi = aiAvailable && _useAiOcr;

    OcrResultTextBox.Text = string.Empty;
    OcrStatsBadge.Visibility = Visibility.Collapsed;
    OcrPlaceholderText.Text = runAi
      ? LocalizationService.GetString("Screenshot_OcrPanel_RunningAi", "AI extracting text...")
      : LocalizationService.GetString("Screenshot_Status_OcrRunning", "Extracting text...");
    OcrPlaceholderText.Visibility = Visibility.Visible;
    ResetOcrFeedbackHint();
    OcrResultPanel.Visibility = Visibility.Visible;
    PositionOcrPanel();

    try
    {
      string text;
      var fellBackToLocal = false;

      if (runAi)
      {
        try
        {
          text = await ScreenshotOverlayWindow.ExtractTextWithVisionAsync(
            output,
            _settings,
            _sharedAccess,
            partial =>
            {
              if (_isClosed || cts.IsCancellationRequested)
              {
                return;
              }

              _ = Dispatcher.BeginInvoke(() =>
              {
                if (_isClosed || cts.IsCancellationRequested || !ReferenceEquals(_ocrCts, cts))
                {
                  return;
                }

                OcrResultTextBox.Text = partial;
                if (!string.IsNullOrWhiteSpace(partial))
                {
                  OcrPlaceholderText.Visibility = Visibility.Collapsed;
                }
              });
            },
            cts.Token);
        }
        catch (OperationCanceledException)
        {
          throw;
        }
        catch
        {
          fellBackToLocal = true;
          text = await ScreenshotOverlayWindow.ExtractTextFromImageAsync(output, cts.Token);
        }
      }
      else
      {
        text = await ScreenshotOverlayWindow.ExtractTextFromImageAsync(output, cts.Token);
      }

      if (_isClosed || cts.IsCancellationRequested)
      {
        return;
      }

      OpenOcrPanelWithResult(text);
      if (fellBackToLocal)
      {
        OcrFeedbackText.Text = LocalizationService.GetString("Screenshot_OcrPanel_FallbackLocal", "AI unavailable, fell back to local OCR");
        OcrFeedbackText.Foreground = OcrFeedbackWarningBrush;
      }
    }
    catch (OperationCanceledException)
    {
      // Replaced by newer extraction or panel closed.
    }
    catch
    {
      if (!_isClosed && !cts.IsCancellationRequested)
      {
        OcrPlaceholderText.Text = LocalizationService.GetString("Screenshot_Status_OcrFailed", "Text extraction failed.");
        OcrPlaceholderText.Visibility = Visibility.Visible;
      }
    }
    finally
    {
      if (ReferenceEquals(_ocrCts, cts))
      {
        _isRunningOcr = false;
        if (!_isClosed)
        {
          BtnOcrReExtract.IsEnabled = true;
          UpdateOcrCopyButtonState();
        }
      }
    }
  }

  private void OpenOcrPanelWithResult(string text)
  {
    OcrResultPanel.Visibility = Visibility.Visible;
    ApplyToolButtonState(BtnOcr, true);
    OcrResultTextBox.Text = text;
    if (string.IsNullOrWhiteSpace(text))
    {
      OcrPlaceholderText.Text = LocalizationService.GetString("Screenshot_OcrPanel_Empty", "No text detected. Adjust selection and retry.");
      OcrPlaceholderText.Visibility = Visibility.Visible;
      OcrStatsBadge.Visibility = Visibility.Collapsed;
    }
    else
    {
      OcrPlaceholderText.Visibility = Visibility.Collapsed;
      UpdateOcrStats();
    }

    ResetOcrFeedbackHint();
    UpdateOcrCopyButtonState();
    PositionOcrPanel();
  }

  private void CloseOcrPanel()
  {
    _ocrCts?.Cancel();
    _isRunningOcr = false;
    _isDraggingOcrPanel = false;
    OcrResultPanel.Visibility = Visibility.Collapsed;
    ApplyToolButtonState(BtnOcr, false);
    if (!_isClosed)
    {
      Focus();
    }
  }

  private void UpdateOcrStats()
  {
    var text = OcrResultTextBox.Text ?? string.Empty;
    if (string.IsNullOrWhiteSpace(text))
    {
      OcrStatsBadge.Visibility = Visibility.Collapsed;
      return;
    }

    var charCount = text.Replace("\r", "").Replace("\n", "").Length;
    var lineCount = text.Replace("\r\n", "\n").Split('\n').Length;
    OcrStatsText.Text = string.Format(
      LocalizationService.GetString("Screenshot_OcrPanel_Stats", "{0} chars · {1} lines"),
      charCount,
      lineCount);
    OcrStatsBadge.Visibility = Visibility.Visible;
    OcrPlaceholderText.Visibility = Visibility.Collapsed;
  }

  private void BtnOcrTranslate_Click(object sender, RoutedEventArgs e)
  {
    if (_isRunningOcr || _onOcrTranslateRequested is null)
    {
      return;
    }

    var text = ScreenshotOverlayWindow.GetActiveOcrActionText(OcrResultTextBox.Text, OcrResultTextBox.SelectedText);
    if (string.IsNullOrWhiteSpace(text))
    {
      return;
    }

    var region = GetPhysicalBoundingRect();
    Close();
    _onOcrTranslateRequested(text, region);
  }

  private void BtnOcrLookup_Click(object sender, RoutedEventArgs e)
  {
    if (_isRunningOcr || _onOcrLookupRequested is null)
    {
      return;
    }

    var text = ScreenshotOverlayWindow.GetActiveOcrActionText(OcrResultTextBox.Text, OcrResultTextBox.SelectedText);
    if (string.IsNullOrWhiteSpace(text))
    {
      return;
    }

    var region = GetPhysicalBoundingRect();
    Close();
    _onOcrLookupRequested(text, region);
  }

  private void UpdateOcrCopyButtonState()
  {
    var hasText = !string.IsNullOrWhiteSpace(OcrResultTextBox.Text);
    var hasSelection = OcrResultTextBox.SelectionLength > 0;
    BtnOcrCopy.IsEnabled = hasText && !_isRunningOcr;
    BtnOcrTranslate.Visibility = _onOcrTranslateRequested is not null ? Visibility.Visible : Visibility.Collapsed;
    BtnOcrTranslate.IsEnabled = hasText && !_isRunningOcr;
    BtnOcrLookup.Visibility = _onOcrLookupRequested is not null ? Visibility.Visible : Visibility.Collapsed;
    BtnOcrLookup.IsEnabled = hasText && !_isRunningOcr;
    BtnOcrCopyText.Text = hasSelection
      ? LocalizationService.GetString("Screenshot_OcrPanel_CopySelected", "Copy selected")
      : LocalizationService.GetString("Screenshot_OcrPanel_CopyAll", "Copy all");
  }

  private void ResetOcrFeedbackHint()
  {
    OcrFeedbackText.Text = LocalizationService.GetString("Screenshot_OcrPanel_Hint", "Select text to copy partially or edit directly");
    OcrFeedbackText.Foreground = OcrFeedbackHintBrush;
  }

  private void PositionOcrPanel()
  {
    if (OcrResultPanel.Visibility != Visibility.Visible)
    {
      return;
    }

    OcrResultPanel.Measure(new WpfSize(OcrResultPanel.Width, double.PositiveInfinity));
    var panelSize = new WpfSize(
      OcrResultPanel.Width > 0 ? OcrResultPanel.Width : OcrResultPanel.DesiredSize.Width,
      Math.Max(180, OcrResultPanel.DesiredSize.Height));
    var overlaySize = new WpfSize(
      Width > 0 ? Width : ActualWidth,
      Height > 0 ? Height : ActualHeight);

    if (_manualOcrPanelPosition is { } manual)
    {
      Canvas.SetLeft(OcrResultPanel, Math.Clamp(manual.X, 8, Math.Max(8, overlaySize.Width - panelSize.Width - 8)));
      Canvas.SetTop(OcrResultPanel, Math.Clamp(manual.Y, 8, Math.Max(8, overlaySize.Height - panelSize.Height - 8)));
      return;
    }

    var pos = ScreenshotOverlayWindow.CalculateOcrPanelPosition(_boundingRect, panelSize, overlaySize);
    Canvas.SetLeft(OcrResultPanel, pos.X);
    Canvas.SetTop(OcrResultPanel, pos.Y);
  }

  private void ShowStatus(string text)
  {
    StatusText.Text = text;
    StatusBadge.Visibility = Visibility.Visible;
    StatusBadge.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
    var badgeSize = StatusBadge.DesiredSize;
    var anchorX = _boundingRect.IsEmpty ? 20 : _boundingRect.Left;
    var anchorY = _boundingRect.IsEmpty ? 20 : _boundingRect.Top - badgeSize.Height - 10;
    if (anchorY < 10)
    {
      anchorY = _boundingRect.IsEmpty ? 20 : _boundingRect.Top + 10;
    }

    var maxLeft = Math.Max(10, ActualWidth - badgeSize.Width - 10);
    var maxTop = Math.Max(10, ActualHeight - badgeSize.Height - 10);
    Canvas.SetLeft(StatusBadge, Math.Clamp(anchorX, 10, maxLeft));
    Canvas.SetTop(StatusBadge, Math.Clamp(anchorY, 10, maxTop));
  }

  private void BtnCopy_Click(object sender, RoutedEventArgs e)
  {
    CopySelection();
    Close();
  }

  private void BtnSave_Click(object sender, RoutedEventArgs e)
  {
    if (SaveSelection())
    {
      Close();
    }
    else
    {
      Focus();
    }
  }

  private void BtnMove_Click(object sender, RoutedEventArgs e)
  {
    CommitTextAnnotation();
    ClearSelectedAnnotation();
    SetActiveAnnotationTool(ScreenshotAnnotationTool.None);
  }

  private void ToggleAnnotationTool(ScreenshotAnnotationTool tool)
  {
    CommitTextAnnotation();
    ClearSelectedAnnotation();
    var nextTool = _annotationSession?.ActiveTool == tool ? ScreenshotAnnotationTool.None : tool;
    SetActiveAnnotationTool(nextTool);
  }

  private void BtnBrush_Click(object sender, RoutedEventArgs e)
  {
    ToggleAnnotationTool(ScreenshotAnnotationTool.Brush);
  }

  private void BtnText_Click(object sender, RoutedEventArgs e)
  {
    ToggleAnnotationTool(ScreenshotAnnotationTool.Text);
  }

  private void BtnRectangle_Click(object sender, RoutedEventArgs e)
  {
    ToggleAnnotationTool(ScreenshotAnnotationTool.Rectangle);
  }

  private void BtnAnnotationColor_Click(object sender, RoutedEventArgs e)
  {
    if (_annotationSession is null ||
        sender is not WpfButton button ||
        button.Tag is not string colorText ||
        WpfColorConverter.ConvertFromString(colorText) is not WpfColor color)
    {
      return;
    }

    if (HasSelectedAnnotation() && !_annotationSession.IsMosaicAnnotation(_selectedAnnotationIndex))
    {
      _annotationSession.SetAnnotationColor(_selectedAnnotationIndex, color);
      if (_editingTextAnnotationIndex == _selectedAnnotationIndex && AnnotationTextBox.Visibility == Visibility.Visible)
      {
        AnnotationTextBox.Foreground = new SolidColorBrush(color);
      }

      RefreshSelectedImagePreview();
      UpdateAnnotationToolbarState();
      return;
    }

    _annotationSession.SetAnnotationColor(color);
    if (AnnotationTextBox.Visibility == Visibility.Visible)
    {
      AnnotationTextBox.Foreground = new SolidColorBrush(color);
    }

    UpdateAnnotationToolbarState();
  }

  private void AnnotationSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
  {
    if (_annotationSession is null || _isSyncingAnnotationToolbar)
    {
      return;
    }

    if (HasSelectedAnnotation())
    {
      _annotationSession.SetAnnotationSize(_selectedAnnotationIndex, GetSelectedAnnotationStoredSize(e.NewValue));
      if (_editingTextAnnotationIndex == _selectedAnnotationIndex && AnnotationTextBox.Visibility == Visibility.Visible)
      {
        AnnotationTextBox.FontSize = Math.Max(12, e.NewValue * 4);
      }

      RefreshSelectedImagePreview();
      UpdateAnnotationToolbarState();
      return;
    }

    _annotationSession.SetAnnotationSize(e.NewValue);
    if (AnnotationTextBox.Visibility == Visibility.Visible)
    {
      AnnotationTextBox.FontSize = Math.Max(12, e.NewValue * 4);
    }

    UpdateAnnotationToolbarState();
  }

  private void AnnotationSizeSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
  {
    var direction = e.Delta > 0 ? 1 : -1;
    AnnotationSizeSlider.Value = Math.Clamp(
      AnnotationSizeSlider.Value + direction,
      AnnotationSizeSlider.Minimum,
      AnnotationSizeSlider.Maximum);
    e.Handled = true;
  }

  private void BtnArrow_Click(object sender, RoutedEventArgs e)
  {
    ToggleAnnotationTool(ScreenshotAnnotationTool.Arrow);
  }

  private void BtnMosaic_Click(object sender, RoutedEventArgs e)
  {
    ToggleAnnotationTool(ScreenshotAnnotationTool.Mosaic);
  }

  private void BtnDeleteSelectedAnnotation_Click(object sender, RoutedEventArgs e)
  {
    DeleteSelectedAnnotation();
  }

  private void DeleteSelectedAnnotation()
  {
    if (_annotationSession is null || !HasSelectedAnnotation())
    {
      return;
    }

    if (_editingTextAnnotationIndex == _selectedAnnotationIndex)
    {
      CancelTextAnnotation();
    }

    if (_annotationSession.RemoveAnnotation(_selectedAnnotationIndex))
    {
      _selectedAnnotationIndex = -1;
      RefreshSelectedImagePreview();
      UpdateAnnotationToolbarState();
    }
  }

  private void UndoAnnotation_CanExecute(object sender, CanExecuteRoutedEventArgs e)
  {
    e.CanExecute = _isEditMode && !_isAnnotating && !_isDraggingAnnotation &&
                   !IsDescendant(AnnotationTextBox, e.OriginalSource as DependencyObject) &&
                   !IsDescendant(OcrResultTextBox, e.OriginalSource as DependencyObject) &&
                   _annotationSession?.Operations.Count > 0;
    e.Handled = true;
  }

  private void UndoAnnotation_Executed(object sender, ExecutedRoutedEventArgs e)
  {
    if (_annotationSession?.Undo() == true)
    {
      NormalizeSelectedAnnotation();
      RefreshSelectedImagePreview();
      UpdateAnnotationToolbarState();
    }

    e.Handled = true;
  }

  private void BtnClear_Click(object sender, RoutedEventArgs e)
  {
    if (_annotationSession is null || _annotationSession.Operations.Count == 0)
    {
      return;
    }

    _annotationSession.ClearAnnotations();
    ClearSelectedAnnotation();
    RefreshSelectedImagePreview();
    UpdateAnnotationToolbarState();
  }

  private void BtnRedraw_Click(object sender, RoutedEventArgs e)
  {
    ResetSelection();
  }

  private void BtnCancel_Click(object sender, RoutedEventArgs e)
  {
    Close();
  }

  private void ResetSelection()
  {
    _pathPoints.Clear();
    _annotationPoints.Clear();
    _isDrawing = false;
    _isDraggingToolbar = false;
    _manualToolbarPosition = null;
    _manualOcrPanelPosition = null;
    CloseOcrPanel();
    _editingTextAnnotationIndex = -1;
    ResetAnnotationDragState();
    ClearSelectedAnnotation();
    _selectedImage = null;
    ApplyEditModeState(ResetEditModeState());
    _completedGeometry = null;
    _boundingRect = Rect.Empty;

    ReleaseMouseCapture();
    FreeformPath.Data = null;
    SelectedAnnotationOutline.Visibility = Visibility.Collapsed;
    EditSurface.Visibility = Visibility.Collapsed;
    EditSurface.Clip = null;
    SelectedImagePreview.Source = null;
    ClearAnnotationPreview();
    UpdateDarkOverlay(null);
    ToolbarContainer.Visibility = Visibility.Collapsed;
    AnnotationStyleBar.Visibility = Visibility.Collapsed;
    StatusBadge.Visibility = Visibility.Collapsed;
    HintBorder.Visibility = Visibility.Visible;

    Cursor = WpfCursors.Pen;
  }

  private void PinSelection()
  {
    CommitTextAnnotation();
    var output = GetCurrentOutputImage();
    if (output == null)
    {
      return;
    }

    if (_settings.ScreenshotAutoCopy)
    {
      CopyToClipboard(output);
    }

    if (_settings.ScreenshotAutoSave)
    {
      _ = SaveToFile(output);
    }

    var dpiScale = GetCurrentSelectionDpiScale();
    var physicalBounds = GetPhysicalBoundingRect();
    _onPinRequested(output, physicalBounds, dpiScale.DpiScaleX, dpiScale.DpiScaleY);
    Close();
  }

  private void CopySelection()
  {
    CommitTextAnnotation();
    var output = GetCurrentOutputImage();
    if (output == null)
    {
      return;
    }

    CopyToClipboard(output);

    if (_settings.ScreenshotAutoSave)
    {
      _ = SaveToFile(output);
    }
  }

  private bool SaveSelection()
  {
    CommitTextAnnotation();
    var output = GetCurrentOutputImage();
    if (output == null)
    {
      return false;
    }

    if (!SaveToFile(output))
    {
      return false;
    }

    if (_settings.ScreenshotAutoCopy)
    {
      CopyToClipboard(output);
    }

    return true;
  }

  private void EnterEditMode()
  {
    if (_completedGeometry is null || _boundingRect.IsEmpty)
    {
      return;
    }

    RefreshDpiScale();
    ApplyEditModeState(CreateEditModeState(_completedGeometry, _boundingRect, _dpiScaleX, _dpiScaleY));
    _selectedImage = null;
    _manualToolbarPosition = null;

    Canvas.SetLeft(EditSurface, _boundingRect.X);
    Canvas.SetTop(EditSurface, _boundingRect.Y);
    EditSurface.Width = _boundingRect.Width;
    EditSurface.Height = _boundingRect.Height;
    EditSurface.Clip = CreateLocalMaskGeometry(_completedGeometry, _boundingRect, 1, 1);
    EditSurface.Visibility = Visibility.Visible;

    SelectedImagePreview.Width = _boundingRect.Width;
    SelectedImagePreview.Height = _boundingRect.Height;

    ClearAnnotationPreview();
    RefreshSelectedImagePreview();
    ShowToolbar();
    SetActiveAnnotationTool(ScreenshotAnnotationTool.None);
  }

  private void RefreshSelectedImagePreview()
  {
    _selectedImage = CropFreeformSelection();
    SelectedImagePreview.Source = _selectedImage is null
      ? null
      : GetOutputImage(_selectedImage, _annotationSession);
  }

  private void SetActiveAnnotationTool(ScreenshotAnnotationTool tool)
  {
    if (_annotationSession is null)
    {
      return;
    }

    _annotationSession.SetActiveTool(tool);
    UpdateAnnotationToolbarState();
    Cursor = GetCursorForActiveAnnotationTool();
  }

  private static void ApplyToolButtonState(WpfButton button, bool isActive)
  {
    button.Background = isActive ? ActiveToolBackground : WpfBrushes.Transparent;
    button.BorderBrush = isActive ? ActiveToolBorder : WpfBrushes.Transparent;
    button.Foreground = isActive ? ActiveToolForeground : DefaultToolForeground;
  }

  private void UpdateAnnotationToolbarState()
  {
    if (_annotationSession is null)
    {
      return;
    }

    ApplyToolButtonState(BtnMove, _annotationSession.ActiveTool == ScreenshotAnnotationTool.None);
    ApplyToolButtonState(BtnBrush, _annotationSession.ActiveTool == ScreenshotAnnotationTool.Brush);
    ApplyToolButtonState(BtnText, _annotationSession.ActiveTool == ScreenshotAnnotationTool.Text);
    ApplyToolButtonState(BtnRectangle, _annotationSession.ActiveTool == ScreenshotAnnotationTool.Rectangle);
    ApplyToolButtonState(BtnArrow, _annotationSession.ActiveTool == ScreenshotAnnotationTool.Arrow);
    ApplyToolButtonState(BtnMosaic, _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic);

    var hasOperations = _annotationSession.Operations.Count > 0;
    BtnUndo.IsEnabled = hasOperations;
    BtnClear.IsEnabled = hasOperations;

    var hasSelected = HasSelectedAnnotation();
    var isMosaicContext = hasSelected
      ? _annotationSession.IsMosaicAnnotation(_selectedAnnotationIndex)
      : _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic;

    var showStyleBar = _annotationSession.ActiveTool != ScreenshotAnnotationTool.None || hasSelected;
    AnnotationStyleBar.Visibility = showStyleBar ? Visibility.Visible : Visibility.Collapsed;
    SelectedAnnotationBadge.Visibility = hasSelected ? Visibility.Visible : Visibility.Collapsed;
    DeleteSelectedDivider.Visibility = hasSelected ? Visibility.Visible : Visibility.Collapsed;
    BtnDeleteSelectedAnnotation.Visibility = hasSelected ? Visibility.Visible : Visibility.Collapsed;
    AnnotationColorDivider.Visibility = isMosaicContext ? Visibility.Collapsed : Visibility.Visible;
    AnnotationColorPanel.Visibility = isMosaicContext ? Visibility.Collapsed : Visibility.Visible;

    var toolbarColor = _annotationSession.CurrentColor;
    var toolbarSize = _annotationSession.CurrentSize;
    if (hasSelected)
    {
      toolbarColor = _annotationSession.GetAnnotationColor(_selectedAnnotationIndex) ?? toolbarColor;
      toolbarSize = GetSelectedAnnotationSliderSize(_selectedAnnotationIndex) ?? toolbarSize;
    }

    _isSyncingAnnotationToolbar = true;
    try
    {
      var clampedToolbarSize = Math.Clamp(toolbarSize, AnnotationSizeSlider.Minimum, AnnotationSizeSlider.Maximum);
      if (Math.Abs(AnnotationSizeSlider.Value - clampedToolbarSize) > 0.01)
      {
        AnnotationSizeSlider.Value = clampedToolbarSize;
      }

      AnnotationSizeValueText.Text = $"{Math.Round(clampedToolbarSize):0}px";
      var dotSize = Math.Clamp(clampedToolbarSize * 1.4 + 2.5, 4, 15);
      AnnotationSizeDot.Width = dotSize;
      AnnotationSizeDot.Height = dotSize;
      AnnotationSizeDot.Fill = isMosaicContext ? MosaicPreviewBrush : new SolidColorBrush(toolbarColor);
    }
    finally
    {
      _isSyncingAnnotationToolbar = false;
    }

    UpdateColorPaletteState(toolbarColor);
    UpdateSelectedAnnotationOutline();
    PositionToolbar();
  }

  private void UpdateSelectedAnnotationOutline()
  {
    if (_annotationSession is null ||
        !HasSelectedAnnotation() ||
        _editingTextAnnotationIndex == _selectedAnnotationIndex ||
        _annotationSession.GetAnnotationBounds(_selectedAnnotationIndex) is not { } imageBounds)
    {
      SelectedAnnotationOutline.Visibility = Visibility.Collapsed;
      return;
    }

    var scaleX = GetEditScaleX();
    var scaleY = GetEditScaleY();
    const double pad = 6;
    Canvas.SetLeft(SelectedAnnotationOutline, imageBounds.Left / scaleX - pad);
    Canvas.SetTop(SelectedAnnotationOutline, imageBounds.Top / scaleY - pad);
    SelectedAnnotationOutline.Width = Math.Max(12, imageBounds.Width / scaleX + pad * 2);
    SelectedAnnotationOutline.Height = Math.Max(12, imageBounds.Height / scaleY + pad * 2);
    SelectedAnnotationOutline.Visibility = Visibility.Visible;
  }

  private void UpdateColorPaletteState(WpfColor selectedColor)
  {
    foreach (var button in new[]
             {
               BtnColorBlue,
               BtnColorRed,
               BtnColorOrange,
               BtnColorYellow,
               BtnColorGreen,
               BtnColorWhite,
               BtnColorBlack,
               BtnColorPurple,
             })
    {
      var isSelected = button.Tag is string colorText &&
                       WpfColorConverter.ConvertFromString(colorText) is WpfColor color &&
                       color == selectedColor;
      button.BorderBrush = isSelected ? WpfBrushes.White : ColorUnselectedBorder;
      button.BorderThickness = isSelected ? new Thickness(2.5) : new Thickness(1.5);
    }
  }

  private void BeginAnnotation(WpfPoint point)
  {
    if (_annotationSession is null)
    {
      return;
    }

    ClearSelectedAnnotation();
    _isAnnotating = true;
    _annotationPoints.Clear();
    _annotationPoints.Add(GetClampedEditSurfacePoint(point));

    ClearAnnotationPreview();
    CaptureMouse();
  }

  private bool TryBeginTextAnnotationReEdit(WpfPoint windowPoint)
  {
    if (_annotationSession is null || _annotationSession.Operations.Count == 0)
    {
      return false;
    }

    var clampedPoint = GetClampedEditSurfacePoint(windowPoint);
    var imagePoint = ToImagePoint(clampedPoint, GetEditScaleX(), GetEditScaleY());
    var operationIndex = _annotationSession.FindAnnotationAt(imagePoint, GetAnnotationHitTolerance());
    if (operationIndex is null ||
        _annotationSession.Operations[operationIndex.Value] is not TextAnnotationOperation textOp)
    {
      return false;
    }

    ClearAnnotationPreview();
    _selectedAnnotationIndex = operationIndex.Value;
    _editingTextAnnotationIndex = operationIndex.Value;

    var scaleX = GetEditScaleX();
    var scaleY = GetEditScaleY();
    var avgScale = (scaleX + scaleY) / 2.0;
    if (avgScale <= 0)
    {
      avgScale = 1.0;
    }

    AnnotationTextBox.Text = textOp.Text;
    AnnotationTextBox.Foreground = new SolidColorBrush(textOp.Color);
    AnnotationTextBox.FontSize = Math.Max(12, textOp.FontSize / avgScale);
    Canvas.SetLeft(AnnotationTextBox, Math.Max(0, textOp.Location.X / scaleX));
    Canvas.SetTop(AnnotationTextBox, Math.Max(0, textOp.Location.Y / scaleY));
    AnnotationTextBox.Visibility = Visibility.Visible;
    AnnotationTextBox.Focus();
    AnnotationTextBox.SelectAll();
    UpdateAnnotationToolbarState();
    return true;
  }

  private void BeginTextAnnotation(WpfPoint windowPoint)
  {
    if (_annotationSession is null)
    {
      return;
    }

    ClearAnnotationPreview();
    _editingTextAnnotationIndex = -1;
    var clampedPoint = GetClampedEditSurfacePoint(windowPoint);
    AnnotationTextBox.Text = string.Empty;
    AnnotationTextBox.Foreground = new SolidColorBrush(_annotationSession.CurrentColor);
    AnnotationTextBox.FontSize = Math.Max(12, _annotationSession.CurrentSize * 4);
    Canvas.SetLeft(AnnotationTextBox, clampedPoint.X);
    Canvas.SetTop(AnnotationTextBox, clampedPoint.Y);
    AnnotationTextBox.Visibility = Visibility.Visible;
    AnnotationTextBox.Focus();
  }

  private void CommitTextAnnotation()
  {
    if (_annotationSession is null || AnnotationTextBox.Visibility != Visibility.Visible)
    {
      return;
    }

    var text = AnnotationTextBox.Text;
    var editIndex = _editingTextAnnotationIndex;
    CancelTextAnnotation();

    if (editIndex >= 0 && editIndex < _annotationSession.Operations.Count)
    {
      _annotationSession.SetTextAnnotationText(editIndex, text);
      NormalizeSelectedAnnotation();
    }
    else
    {
      var previewLocation = new WpfPoint(
        Canvas.GetLeft(AnnotationTextBox),
        Canvas.GetTop(AnnotationTextBox));
      var scaleX = GetEditScaleX();
      var scaleY = GetEditScaleY();
      var fontSize = Math.Max(12, _annotationSession.CurrentSize * 4) * ((scaleX + scaleY) / 2.0);

      _annotationSession.CommitText(
        ToImagePoint(previewLocation, scaleX, scaleY),
        text,
        _annotationSession.CurrentColor,
        fontSize);
    }

    RefreshSelectedImagePreview();
    UpdateAnnotationToolbarState();
  }

  private void CancelTextAnnotation()
  {
    _editingTextAnnotationIndex = -1;
    AnnotationTextBox.Visibility = Visibility.Collapsed;
    AnnotationTextBox.Text = string.Empty;
  }

  private void AnnotationTextBox_KeyDown(object sender, WpfKeyEventArgs e)
  {
    if (ShouldCommitTextAnnotationKey(e.Key, Keyboard.Modifiers))
    {
      CommitTextAnnotation();
      Focus();
      e.Handled = true;
      return;
    }

    if (e.Key == Key.Escape)
    {
      CancelTextAnnotation();
      UpdateSelectedAnnotationOutline();
      Focus();
      e.Handled = true;
    }
  }

  private void AnnotationTextBox_LostFocus(object sender, RoutedEventArgs e)
  {
    CommitTextAnnotation();
  }

  private void UpdateAnnotationPreview(WpfPoint point)
  {
    if (_annotationSession is null || !_isAnnotating)
    {
      return;
    }

    var currentPoint = GetClampedEditSurfacePoint(point);

    if (_annotationSession.ActiveTool is ScreenshotAnnotationTool.Brush or ScreenshotAnnotationTool.Mosaic)
    {
      if (_annotationPoints.Count == 0 || (currentPoint - _annotationPoints[^1]).Length >= 1.5)
      {
        _annotationPoints.Add(currentPoint);
        UpdateStrokePreview();
      }

      return;
    }

    if (_annotationSession.ActiveTool == ScreenshotAnnotationTool.Arrow)
    {
      UpdateArrowPreview(_annotationPoints[0], currentPoint);
      return;
    }

    UpdateRectanglePreview(_annotationPoints[0], currentPoint);
  }

  private void CommitAnnotation(WpfPoint point)
  {
    if (_annotationSession is null || !_isAnnotating)
    {
      return;
    }

    _isAnnotating = false;
    ReleaseMouseCapture();

    var endPoint = GetClampedEditSurfacePoint(point);
    var scaleX = GetEditScaleX();
    var scaleY = GetEditScaleY();

    switch (_annotationSession.ActiveTool)
    {
      case ScreenshotAnnotationTool.Brush:
      case ScreenshotAnnotationTool.Mosaic:
        if (_annotationPoints.Count == 1 && (_annotationPoints[0] - endPoint).Length >= 1.5)
        {
          _annotationPoints.Add(endPoint);
        }

        if (_annotationPoints.Count >= 2)
        {
          var imagePoints = new WpfPoint[_annotationPoints.Count];
          for (var index = 0; index < _annotationPoints.Count; index++)
          {
            imagePoints[index] = ToImagePoint(_annotationPoints[index], scaleX, scaleY);
          }

          _annotationSession.CommitStroke(
            imagePoints,
            _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic ? Colors.Transparent : _annotationSession.CurrentColor,
            GetStrokeThickness(_annotationSession.ActiveTool));
        }
        break;

      case ScreenshotAnnotationTool.Rectangle:
        var previewBounds = CreateNormalizedRect(_annotationPoints[0], endPoint);
        if (previewBounds.Width >= 1 && previewBounds.Height >= 1)
        {
          _annotationSession.CommitRectangle(
            new Rect(
              previewBounds.X * scaleX,
              previewBounds.Y * scaleY,
              previewBounds.Width * scaleX,
              previewBounds.Height * scaleY),
            _annotationSession.CurrentColor,
            GetStrokeThickness(ScreenshotAnnotationTool.Rectangle));
        }
        break;

      case ScreenshotAnnotationTool.Arrow:
        if ((_annotationPoints[0] - endPoint).Length >= 1.5)
        {
          _annotationSession.CommitArrow(
            ToImagePoint(_annotationPoints[0], scaleX, scaleY),
            ToImagePoint(endPoint, scaleX, scaleY),
            _annotationSession.CurrentColor,
            GetStrokeThickness(ScreenshotAnnotationTool.Arrow));
        }
        break;
    }

    _annotationPoints.Clear();
    ClearAnnotationPreview();
    RefreshSelectedImagePreview();
    UpdateAnnotationToolbarState();
  }

  private void UpdateStrokePreview()
  {
    if (_annotationPoints.Count < 2 || _annotationSession is null)
    {
      AnnotationStrokePreview.Visibility = Visibility.Collapsed;
      return;
    }

    var figure = new PathFigure { StartPoint = _annotationPoints[0], IsClosed = false, IsFilled = false };
    for (var index = 1; index < _annotationPoints.Count; index++)
    {
      figure.Segments.Add(new LineSegment(_annotationPoints[index], true));
    }

    AnnotationStrokePreview.Data = new PathGeometry(new[] { figure });
    AnnotationStrokePreview.Fill = WpfBrushes.Transparent;
    AnnotationStrokePreview.Stroke = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic
      ? MosaicPreviewBrush
      : new SolidColorBrush(_annotationSession.CurrentColor);
    AnnotationStrokePreview.StrokeThickness = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic
      ? _annotationSession.CurrentSize * MosaicSizeMultiplier
      : _annotationSession.CurrentSize;
    AnnotationStrokePreview.Visibility = Visibility.Visible;
  }

  private void UpdateRectanglePreview(WpfPoint startPoint, WpfPoint endPoint)
  {
    var bounds = CreateNormalizedRect(startPoint, endPoint);
    AnnotationRectanglePreview.Stroke = new SolidColorBrush(_annotationSession?.CurrentColor ?? Colors.DeepSkyBlue);
    AnnotationRectanglePreview.StrokeThickness = _annotationSession?.CurrentSize ?? BrushPreviewThickness;
    AnnotationRectanglePreview.Width = bounds.Width;
    AnnotationRectanglePreview.Height = bounds.Height;
    Canvas.SetLeft(AnnotationRectanglePreview, bounds.X);
    Canvas.SetTop(AnnotationRectanglePreview, bounds.Y);
    AnnotationRectanglePreview.Visibility = Visibility.Visible;
  }

  private void UpdateArrowPreview(WpfPoint startPoint, WpfPoint endPoint)
  {
    if ((endPoint - startPoint).Length < 1)
    {
      AnnotationStrokePreview.Visibility = Visibility.Collapsed;
      return;
    }

    AnnotationStrokePreview.Data = ScreenshotAnnotationRenderer.BuildFilledArrowGeometry(
      startPoint,
      endPoint,
      _annotationSession?.CurrentSize ?? BrushPreviewThickness);
    AnnotationStrokePreview.Fill = new SolidColorBrush(_annotationSession?.CurrentColor ?? Colors.DeepSkyBlue);
    AnnotationStrokePreview.Stroke = null;
    AnnotationStrokePreview.Visibility = Visibility.Visible;
  }

  private void ClearAnnotationPreview()
  {
    AnnotationStrokePreview.Data = null;
    AnnotationStrokePreview.Fill = WpfBrushes.Transparent;
    AnnotationStrokePreview.Visibility = Visibility.Collapsed;
    AnnotationRectanglePreview.Visibility = Visibility.Collapsed;
    AnnotationRectanglePreview.Width = 0;
    AnnotationRectanglePreview.Height = 0;
    CancelTextAnnotation();
  }

  private void ApplyEditModeState(EditModeState state)
  {
    _isEditMode = state.IsEditMode;
    _isAnnotating = state.IsAnnotating;
    _annotationSession = state.AnnotationSession;
  }

  private bool HasSelectedAnnotation()
  {
    return _annotationSession is not null &&
           _selectedAnnotationIndex >= 0 &&
           _selectedAnnotationIndex < _annotationSession.Operations.Count;
  }

  private void ClearSelectedAnnotation()
  {
    if (_selectedAnnotationIndex < 0)
    {
      return;
    }

    _selectedAnnotationIndex = -1;
    if (_annotationSession is not null)
    {
      UpdateAnnotationToolbarState();
    }
  }

  private void NormalizeSelectedAnnotation()
  {
    if (!HasSelectedAnnotation())
    {
      _selectedAnnotationIndex = -1;
    }
  }

  private double? GetSelectedAnnotationSliderSize(int operationIndex)
  {
    if (_annotationSession is null ||
        operationIndex < 0 ||
        operationIndex >= _annotationSession.Operations.Count ||
        _annotationSession.GetAnnotationSize(operationIndex) is not { } storedSize)
    {
      return null;
    }

    var scale = (GetEditScaleX() + GetEditScaleY()) / 2.0;
    if (scale <= 0)
    {
      scale = 1.0;
    }

    return _annotationSession.Operations[operationIndex] switch
    {
      TextAnnotationOperation => storedSize / (scale * 4.0),
      BrushStrokeAnnotationOperation { IsMosaic: true } => storedSize / (scale * MosaicSizeMultiplier),
      _ => storedSize / scale,
    };
  }

  private double GetSelectedAnnotationStoredSize(double sliderSize)
  {
    var scale = (GetEditScaleX() + GetEditScaleY()) / 2.0;
    if (scale <= 0)
    {
      scale = 1.0;
    }

    return _annotationSession?.Operations[_selectedAnnotationIndex] switch
    {
      TextAnnotationOperation => sliderSize * 4.0 * scale,
      BrushStrokeAnnotationOperation { IsMosaic: true } => sliderSize * MosaicSizeMultiplier * scale,
      _ => sliderSize * scale,
    };
  }

  private bool TryBeginAnnotationDrag(WpfPoint windowPoint)
  {
    if (_annotationSession is null || _annotationSession.Operations.Count == 0)
    {
      return false;
    }

    var clampedPoint = GetClampedEditSurfacePoint(windowPoint);
    var imagePoint = ToImagePoint(clampedPoint, GetEditScaleX(), GetEditScaleY());
    var operationIndex = _annotationSession.FindAnnotationAt(imagePoint, GetAnnotationHitTolerance());
    if (operationIndex is null)
    {
      return false;
    }

    ClearAnnotationPreview();
    _selectedAnnotationIndex = operationIndex.Value;
    _isDraggingAnnotation = true;
    _draggedAnnotationIndex = operationIndex.Value;
    _lastAnnotationDragImagePoint = imagePoint;
    UpdateAnnotationToolbarState();
    Cursor = WpfCursors.SizeAll;
    CaptureMouse();
    return true;
  }

  private void UpdateAnnotationDrag(WpfPoint windowPoint)
  {
    if (_annotationSession is null || _draggedAnnotationIndex < 0)
    {
      return;
    }

    var clampedPoint = GetClampedEditSurfacePoint(windowPoint);
    var imagePoint = ToImagePoint(clampedPoint, GetEditScaleX(), GetEditScaleY());
    var delta = imagePoint - _lastAnnotationDragImagePoint;
    if (Math.Abs(delta.X) < 0.01 && Math.Abs(delta.Y) < 0.01)
    {
      return;
    }

    if (_annotationSession.MoveAnnotation(_draggedAnnotationIndex, delta))
    {
      _lastAnnotationDragImagePoint = imagePoint;
      RefreshSelectedImagePreview();
      UpdateSelectedAnnotationOutline();
    }
  }

  private void EndAnnotationDrag()
  {
    ResetAnnotationDragState();
    ReleaseMouseCapture();
    UpdateAnnotationToolbarState();
    Cursor = GetCursorForActiveAnnotationTool();
  }

  private void ResetAnnotationDragState()
  {
    _isDraggingAnnotation = false;
    _draggedAnnotationIndex = -1;
    _lastAnnotationDragImagePoint = default;
  }

  private double GetAnnotationHitTolerance()
  {
    var scale = (GetEditScaleX() + GetEditScaleY()) / 2.0;
    return Math.Max(6, 6 * scale);
  }

  private WpfCursor GetCursorForActiveAnnotationTool()
  {
    return _annotationSession?.ActiveTool switch
    {
      ScreenshotAnnotationTool.Brush or ScreenshotAnnotationTool.Mosaic => WpfCursors.Pen,
      ScreenshotAnnotationTool.Text => WpfCursors.IBeam,
      ScreenshotAnnotationTool.Rectangle or ScreenshotAnnotationTool.Arrow => WpfCursors.Cross,
      _ => WpfCursors.Arrow,
    };
  }

  private WpfPoint GetClampedEditSurfacePoint(WpfPoint point)
  {
    var editX = point.X - _boundingRect.X;
    var editY = point.Y - _boundingRect.Y;

    return new WpfPoint(
      Math.Clamp(editX, 0, Math.Max(0, _boundingRect.Width)),
      Math.Clamp(editY, 0, Math.Max(0, _boundingRect.Height)));
  }

  private bool IsWithinEditableMask(WpfPoint windowPoint)
  {
    return IsWithinEditableMask(_annotationSession, _boundingRect, windowPoint);
  }

  internal static bool IsWithinEditableMask(
    ScreenshotAnnotationSession? annotationSession,
    Rect boundingRect,
    WpfPoint windowPoint)
  {
    if (annotationSession is null ||
        windowPoint.X < boundingRect.X ||
        windowPoint.Y < boundingRect.Y ||
        windowPoint.X > boundingRect.Right ||
        windowPoint.Y > boundingRect.Bottom)
    {
      return false;
    }

    var clampedPoint = new WpfPoint(
      Math.Clamp(windowPoint.X - boundingRect.X, 0, Math.Max(0, boundingRect.Width)),
      Math.Clamp(windowPoint.Y - boundingRect.Y, 0, Math.Max(0, boundingRect.Height)));

    var scaleX = boundingRect.Width <= 0 ? 1 : annotationSession.CanvasSize.Width / boundingRect.Width;
    var scaleY = boundingRect.Height <= 0 ? 1 : annotationSession.CanvasSize.Height / boundingRect.Height;

    return annotationSession.EditMask.FillContains(ToImagePoint(clampedPoint, scaleX, scaleY));
  }

  internal static bool ShouldCommitTextDraftBeforeStartingNewTextAnnotation(
    bool isTextBoxVisible,
    ScreenshotAnnotationTool activeTool,
    bool isTextBoxClick)
  {
    return isTextBoxVisible &&
           activeTool == ScreenshotAnnotationTool.Text &&
           !isTextBoxClick;
  }

  internal static bool ShouldCommitTextAnnotationKey(Key key, ModifierKeys modifiers)
  {
    return key == Key.Enter && !modifiers.HasFlag(ModifierKeys.Shift);
  }

  private double GetEditScaleX()
  {
    return _boundingRect.Width <= 0 ? 1 : _annotationSession?.CanvasSize.Width / _boundingRect.Width ?? 1;
  }

  private double GetEditScaleY()
  {
    return _boundingRect.Height <= 0 ? 1 : _annotationSession?.CanvasSize.Height / _boundingRect.Height ?? 1;
  }

  private double GetStrokeThickness(ScreenshotAnnotationTool tool)
  {
    var scale = (GetEditScaleX() + GetEditScaleY()) / 2.0;
    var currentSize = _annotationSession?.CurrentSize ?? BrushPreviewThickness;
    return tool switch
    {
      ScreenshotAnnotationTool.Mosaic => currentSize * MosaicSizeMultiplier * scale,
      _ => currentSize * scale,
    };
  }

  private void RefreshDpiScale()
  {
    var dpi = GetActiveOverlayDpiScale(_virtualScreenPx);
    _dpiScaleX = dpi.DpiScaleX;
    _dpiScaleY = dpi.DpiScaleY;
  }

  private DpiScale GetCurrentSelectionDpiScale()
  {
    RefreshDpiScale();
    var pixelBounds = GetPixelBounds(_boundingRect, _dpiScaleX, _dpiScaleY);
    return CreateSelectionDpiScale(pixelBounds, _boundingRect, _dpiScaleX, _dpiScaleY);
  }

  private static Rect CreateNormalizedRect(WpfPoint startPoint, WpfPoint endPoint)
  {
    return new Rect(
      Math.Min(startPoint.X, endPoint.X),
      Math.Min(startPoint.Y, endPoint.Y),
      Math.Abs(endPoint.X - startPoint.X),
      Math.Abs(endPoint.Y - startPoint.Y));
  }

  private static WpfPoint ToImagePoint(WpfPoint editPoint, double scaleX, double scaleY)
  {
    return new WpfPoint(editPoint.X * scaleX, editPoint.Y * scaleY);
  }

  private static Geometry CreateLocalMaskGeometry(
    PathGeometry completedGeometry,
    Rect boundingRect,
    double scaleX,
    double scaleY)
  {
    var localGeometry = completedGeometry.Clone();
    var transformGroup = new TransformGroup();
    transformGroup.Children.Add(new TranslateTransform(-boundingRect.X, -boundingRect.Y));
    transformGroup.Children.Add(new ScaleTransform(scaleX, scaleY));
    localGeometry.Transform = transformGroup;
    localGeometry.Freeze();
    return localGeometry;
  }

  internal static BitmapSource RenderFreeformSelection(
    BitmapSource croppedBitmap,
    PathGeometry completedGeometry,
    Rect boundingRect,
    PixelBounds pixelBounds)
  {
    var drawingVisual = new DrawingVisual();
    using (var dc = drawingVisual.RenderOpen())
    {
      var pixelMask = CreateLocalMaskGeometry(
        completedGeometry,
        boundingRect,
        pixelBounds.Width / Math.Max(1, boundingRect.Width),
        pixelBounds.Height / Math.Max(1, boundingRect.Height));

      dc.PushClip(pixelMask);
      dc.DrawImage(croppedBitmap, new Rect(0, 0, pixelBounds.Width, pixelBounds.Height));
      dc.Pop();
    }

    var renderTarget = new RenderTargetBitmap(
      pixelBounds.Width,
      pixelBounds.Height,
      croppedBitmap.DpiX,
      croppedBitmap.DpiY,
      PixelFormats.Pbgra32);

    renderTarget.Render(drawingVisual);
    renderTarget.Freeze();
    return renderTarget;
  }

  internal static PixelBounds GetPixelBounds(Rect boundingRect, double dpiScaleX, double dpiScaleY)
  {
    return new PixelBounds(
      X: (int)(boundingRect.X * dpiScaleX),
      Y: (int)(boundingRect.Y * dpiScaleY),
      Width: Math.Max(1, (int)(boundingRect.Width * dpiScaleX)),
      Height: Math.Max(1, (int)(boundingRect.Height * dpiScaleY)));
  }

  private static bool IsDescendant(DependencyObject ancestor, DependencyObject? child)
  {
    while (child is not null)
    {
      if (ReferenceEquals(child, ancestor))
      {
        return true;
      }

      child = child is Visual or System.Windows.Media.Media3D.Visual3D
        ? VisualTreeHelper.GetParent(child)
        : LogicalTreeHelper.GetParent(child);
    }

    return false;
  }

  private static void CopyToClipboard(BitmapSource image)
  {
    try
    {
      WpfClipboard.SetImage(image);
    }
    catch
    {
      // Clipboard may be locked
    }
  }

  private bool SaveToFile(BitmapSource image)
  {
    try
    {
      var dialog = new WpfSaveFileDialog
      {
        Filter = LocalizationService.GetString("FileDialog_ImageFilter", "PNG Image|*.png|JPEG Image|*.jpg|BMP Image|*.bmp"),
        DefaultExt = ".png",
        FileName = $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}",
        InitialDirectory = string.IsNullOrWhiteSpace(_settings.ScreenshotSavePath)
          ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
          : _settings.ScreenshotSavePath
      };

      if (dialog.ShowDialog() != true)
      {
        return false;
      }

      var ext = Path.GetExtension(dialog.FileName).ToLowerInvariant();
      BitmapEncoder encoder = ext switch
      {
        ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
        ".bmp" => new BmpBitmapEncoder(),
        _ => new PngBitmapEncoder()
      };

      encoder.Frames.Add(BitmapFrame.Create(image));
      using var fileStream = new FileStream(dialog.FileName, FileMode.Create);
      encoder.Save(fileStream);
      return true;
    }
    catch
    {
      // Save failed, ignore
      return false;
    }
  }
}
