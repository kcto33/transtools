using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;

using DrawingPoint = System.Drawing.Point;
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

public sealed partial class ScreenshotOverlayWindow : Window, IScreenshotOverlaySessionWindow
{
  internal sealed record EditModeState(
    bool IsEditMode,
    bool IsAnnotating,
    WinRect SelectedRegion,
    Rect SelectionBounds,
    ScreenshotAnnotationSession? AnnotationSession);

  internal sealed record OverlayPresentation(Rect OverlayBoundsDip, WpfSize BackgroundSizeDip);

  internal sealed record OverlayMetrics(
    WinRect VirtualScreenPx,
    double DpiScaleX,
    double DpiScaleY,
    Rect OverlayBoundsDip,
    WpfSize BackgroundSizeDip);

  internal enum SelectionAdjustmentKind
  {
    None,
    Move,
    ResizeLeft,
    ResizeTop,
    ResizeRight,
    ResizeBottom,
    ResizeTopLeft,
    ResizeTopRight,
    ResizeBottomRight,
    ResizeBottomLeft
  }

  private const double BrushPreviewThickness = 3;
  private const double RectanglePreviewThickness = 3;
  private const double MosaicSizeMultiplier = 4.0;
  private const double MinimumSelectionSizeDip = 10;
  private const double SelectionResizeHandleSizeDip = 12;
  private const double SelectionMoveBorderToleranceDip = 6;
  private const int WindowClickDragThresholdPx = 5;
  private const int LoupeGridSize = 11;

  private static readonly SolidColorBrush ActiveToolBackground = CreateFrozenBrush(WpfColor.FromArgb(62, 14, 165, 233));
  private static readonly SolidColorBrush ActiveToolBorder = CreateFrozenBrush(WpfColor.FromArgb(165, 56, 189, 248));
  private static readonly SolidColorBrush ActiveToolForeground = CreateFrozenBrush(WpfColor.FromRgb(56, 189, 248));
  private static readonly SolidColorBrush DefaultToolForeground = CreateFrozenBrush(WpfColor.FromRgb(229, 231, 235));
  private static readonly SolidColorBrush ColorUnselectedBorder = CreateFrozenBrush(WpfColor.FromArgb(85, 255, 255, 255));
  private static readonly SolidColorBrush MosaicPreviewBrush = CreateFrozenBrush(WpfColor.FromRgb(245, 158, 11));

  private static readonly HttpClient SharedVisionOcrHttpClient = new(new SocketsHttpHandler
  {
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    AutomaticDecompression = DecompressionMethods.All,
  });
  private static readonly ConditionalWeakTable<BitmapSource, string> ExtractedImageOcrCache = new();
  private static readonly SolidColorBrush OcrFeedbackWarningBrush = CreateFrozenBrush(WpfColor.FromRgb(251, 191, 36));

  private readonly AppSettings _settings;
  private readonly SharedAccessService? _sharedAccess;
  private readonly Action<BitmapSource, WinRect, double, double> _onPinRequested;
  private readonly Action? _onFreeformRequested;
  private readonly Action<WinRect, double, double>? _onLongScreenshotRequested;
  private readonly Action<WinRect, double, double>? _onGifRecordingRequested;
  private readonly Action<string, WinRect>? _onOcrTranslateRequested;
  private readonly Action<string, WinRect>? _onOcrLookupRequested;
  private readonly Action<BitmapSource, WinRect>? _onTranslateImageRequested;
  private readonly IReadOnlyList<WinRect> _detectedWindowRects;
  private readonly List<WpfPoint> _annotationPoints = [];
  private readonly byte[] _loupePixelBuffer = new byte[LoupeGridSize * LoupeGridSize * 4];
  private readonly SolidColorBrush _loupeSwatchBrush = new(Colors.Black);
  private WriteableBitmap? _loupeBitmap;
  private WpfColor _lastSampledColor = Colors.Black;
  private bool _hasSampledColor;
  private WinRect? _hoveredWindowRectPx;
  private bool _hasDraggedSelection;
  private readonly OverlayWindowPresenter _presenter = new();
  private readonly RectangleGeometry _darkOverlayFullRect = new();
  private readonly RectangleGeometry _darkOverlayCutoutRect = new();
  private readonly GeometryGroup _darkOverlaySingleSelectionGeometry;

  private WpfPoint _startPoint;
  private DrawingPoint _startPointPx;
  private bool _isSelecting;
  private bool _isEditMode;
  private bool _isAnnotating;
  private bool _isDraggingAnnotation;
  private int _draggedAnnotationIndex = -1;
  private int _selectedAnnotationIndex = -1;
  private int _editingTextAnnotationIndex = -1;
  private WpfPoint _lastAnnotationDragImagePoint;
  private bool _isSyncingAnnotationToolbar;
  private bool _isAdjustingSelection;
  private bool _isDraggingToolbar;
  private bool _isClosingAction;
  private WpfPoint _toolbarDragStartPoint;
  private WpfPoint _toolbarDragStartPosition;
  private WpfPoint? _manualToolbarPosition;
  private SelectionAdjustmentKind _selectionAdjustmentKind = SelectionAdjustmentKind.None;
  private WpfPoint _selectionAdjustmentStartPoint;
  private Rect _selectionAdjustmentStartBounds = Rect.Empty;
  private WinRect _selectedRegion;
  private Rect _selectionBounds = Rect.Empty;
  private BitmapSource? _capturedScreen;
  private BitmapSource? _selectedImage;
  private ScreenshotAnnotationSession? _annotationSession;
  private readonly WinRect? _explicitTargetBoundsPx;
  private System.Drawing.Rectangle _virtualScreenPx;
  private OverlayMetrics _metrics = CreateOverlayMetrics(WinRect.Empty, new WpfSize(1, 1), 1.0, 1.0);
  private double _dpiScaleX = 1.0;
  private double _dpiScaleY = 1.0;
  private bool _isSyncingOverlayBounds;
  private bool _isRunningOcr;
  private bool _useAiOcr;
  private bool _isDraggingOcrPanel;
  private WpfPoint _ocrPanelDragStartPoint;
  private WpfPoint _ocrPanelDragStartPosition;
  private WpfPoint? _manualOcrPanelPosition;
  private CancellationTokenSource? _ocrCts;
  private bool _isClosed;

  public ScreenshotOverlayWindow(
    AppSettings settings,
    Action<BitmapSource, WinRect, double, double> onPinRequested,
    Action? onFreeformRequested = null,
    Action<WinRect, double, double>? onLongScreenshotRequested = null,
    Action<WinRect, double, double>? onGifRecordingRequested = null,
    BitmapSource? initialCapturedScreen = null)
    : this(
      settings,
      onPinRequested,
      onFreeformRequested,
      onLongScreenshotRequested,
      onGifRecordingRequested,
      initialCapturedScreen,
      sharedAccess: null)
  {
  }

  internal ScreenshotOverlayWindow(
    AppSettings settings,
    Action<BitmapSource, WinRect, double, double> onPinRequested,
    Action? onFreeformRequested,
    Action<WinRect, double, double>? onLongScreenshotRequested,
    Action<WinRect, double, double>? onGifRecordingRequested,
    BitmapSource? initialCapturedScreen,
    SharedAccessService? sharedAccess,
    Action<string, WinRect>? onOcrTranslateRequested = null,
    Action<string, WinRect>? onOcrLookupRequested = null,
    WinRect? targetBoundsPx = null,
    Action<BitmapSource, WinRect>? onTranslateImageRequested = null,
    IReadOnlyList<WinRect>? detectedWindowRects = null)
  {
    _settings = settings;
    _sharedAccess = sharedAccess;
    _useAiOcr = !RapidOcrModelManager.Default.IsReady && QwenLookupClient.CanUseVisionOcr(settings, sharedAccess);
    _onPinRequested = onPinRequested;
    _onFreeformRequested = onFreeformRequested;
    _onLongScreenshotRequested = onLongScreenshotRequested;
    _onGifRecordingRequested = onGifRecordingRequested;
    _onOcrTranslateRequested = onOcrTranslateRequested;
    _onOcrLookupRequested = onOcrLookupRequested;
    _onTranslateImageRequested = onTranslateImageRequested;
    _detectedWindowRects = detectedWindowRects ?? [];
    _capturedScreen = initialCapturedScreen;
    _explicitTargetBoundsPx = targetBoundsPx;
    _darkOverlaySingleSelectionGeometry = new GeometryGroup
    {
      FillRule = FillRule.EvenOdd,
      Children =
      {
        _darkOverlayFullRect,
        _darkOverlayCutoutRect,
      },
    };

    InitializeComponent();

    BtnLongScreenshot.IsEnabled = _onLongScreenshotRequested is not null;
    BtnGif.IsEnabled = _onGifRecordingRequested is not null;
    BtnTranslate.Visibility = _onTranslateImageRequested is not null ? Visibility.Visible : Visibility.Collapsed;

    PrepareInitialLayoutBeforeShow();

    Loaded += OnLoaded;
    MouseLeftButtonDown += OnMouseLeftButtonDown;
    MouseMove += OnMouseMove;
    MouseLeftButtonUp += OnMouseLeftButtonUp;
    MouseDown += OnMouseDown;
    KeyDown += OnKeyDown;
    PreviewKeyDown += OnSelectionMoveKeyChanged;
    PreviewKeyUp += OnSelectionMoveKeyChanged;
  }

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);
    var targetBoundsPx = ResolveOverlayTargetBoundsPx();
    _presenter.Attach(this, targetBoundsPx, cloakOnAttach: true);
    ApplyOverlayLayout(_capturedScreen);
    PositionOverlayHintOnCursorMonitor();
    UpdateDarkOverlay(null);
  }

  private void OnLoaded(object sender, RoutedEventArgs e)
  {
    ApplyOverlayLayout(_capturedScreen);
    PositionOverlayHintOnCursorMonitor();
    UpdateDarkOverlay(null);

    Focus();
    Cursor = WpfCursors.Cross;

    if (ShouldBeginBackgroundCapture(_capturedScreen))
    {
      _ = BeginCaptureAllScreensAsync();
    }
  }

  protected override void OnContentRendered(EventArgs e)
  {
    base.OnContentRendered(e);
    if (!ShouldBeginBackgroundCapture(_capturedScreen))
    {
      _presenter.ScheduleRevealAfterFirstFrame();
    }
  }

  protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
  {
    _presenter.CloakForHideOrClose();
    base.OnClosing(e);
  }

  private void PositionOverlayHintOnCursorMonitor()
  {
    var targetWork = _virtualScreenPx;
    if (NativeMethods.GetCursorPos(out var cursor))
    {
      targetWork = System.Windows.Forms.Screen.FromPoint(new DrawingPoint(cursor.X, cursor.Y)).WorkingArea;
    }

    var hintPos = CreateOverlayPointFromScreenPixel(new DrawingPoint(targetWork.Left + 20, targetWork.Top + 20));
    Canvas.SetLeft(OverlayHint, Math.Max(0, hintPos.X));
    Canvas.SetTop(OverlayHint, Math.Max(0, hintPos.Y));
  }

  protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
  {
    base.OnDpiChanged(oldDpi, newDpi);
    if (_isClosed || !IsVisible || _isSyncingOverlayBounds)
    {
      return;
    }

    ApplyOverlayLayout(_capturedScreen, newDpi);
    RefreshOverlayDarkening();
  }

  protected override void OnClosed(EventArgs e)
  {
    _isClosed = true;
    _presenter.Dispose();
    _ocrCts?.Cancel();
    _ocrCts?.Dispose();
    _ocrCts = null;
    _lookupResult?.TrySetResult(_lookupOutput);
    _lookupOutput = [];
    var hadCapturedScreen = _capturedScreen is not null;
    _capturedScreen = null;
    _selectedImage = null;
    _annotationSession?.ClearAnnotations();
    _annotationSession = null;
    BackgroundImage.Source = null;
    SelectedImagePreview.Source = null;
    LoupeImage.Source = null;
    _loupeBitmap = null;
    DarkOverlay.Data = null;
    base.OnClosed(e);
    if (hadCapturedScreen)
    {
      MemoryReclaimService.ScheduleReclaim();
    }
  }

  private async Task BeginCaptureAllScreensAsync()
  {
    BitmapSource? bitmap = null;
    var hiddenForCapture = false;
    try
    {
      await Dispatcher.InvokeAsync(() =>
      {
        if (ShouldHideOverlayDuringBackgroundCapture(_isClosed, IsVisible))
        {
          hiddenForCapture = true;
          _presenter.CloakForHideOrClose();
          Hide();
        }
      });

      bitmap = await Task.Run(CaptureAllScreensBitmapSource);
      await Dispatcher.InvokeAsync(() =>
      {
        if (ShouldAssignCapturedBackground(_isClosed, bitmap))
        {
          _capturedScreen = bitmap;
          ApplyOverlayLayout(_capturedScreen);
          RefreshOverlayDarkening();
          if (_isEditMode)
          {
            RefreshSelectedImagePreview();
          }
        }

        if (ShouldRestoreOverlayAfterBackgroundCapture(hiddenForCapture, _isClosed))
        {
          Show();
          Cursor = WpfCursors.Cross;
        }

        _presenter.ScheduleRevealAfterFirstFrame();
      });
    }
    catch
    {
      // Best effort only. The overlay can still function without a frozen background.
      await Dispatcher.InvokeAsync(() =>
      {
        if (ShouldRestoreOverlayAfterBackgroundCapture(hiddenForCapture, _isClosed))
        {
          Show();
          Cursor = WpfCursors.Cross;
        }

        _presenter.ScheduleRevealAfterFirstFrame();
      });
    }
  }

  private BitmapSource? CaptureAllScreensBitmapSource()
  {
    var targetBoundsPx = ResolveOverlayTargetBoundsPx();
    return ScreenCaptureService.CaptureRegion(targetBoundsPx);
  }

  private WinRect ResolveOverlayTargetBoundsPx()
  {
    return _explicitTargetBoundsPx is { Width: > 0, Height: > 0 } explicitBounds
      ? explicitBounds
      : ScreenMetricsService.GetOverlayTargetBoundsPx();
  }

  internal static bool ShouldAssignCapturedBackground(bool isClosed, BitmapSource? bitmap)
  {
    return !isClosed && bitmap is not null;
  }

  internal static bool ShouldHideOverlayDuringBackgroundCapture(bool isClosed, bool isVisible)
  {
    return !isClosed && isVisible;
  }

  internal static bool ShouldRestoreOverlayAfterBackgroundCapture(bool wasHiddenForCapture, bool isClosed)
  {
    return wasHiddenForCapture && !isClosed;
  }

  internal static bool ShouldBeginBackgroundCapture(BitmapSource? initialCapturedScreen)
  {
    return initialCapturedScreen is null;
  }

  private static SolidColorBrush CreateFrozenBrush(WpfColor color)
  {
    var brush = new SolidColorBrush(color);
    brush.Freeze();
    return brush;
  }

  internal static string[] GetToolbarButtonOrder()
  {
    return
    [
      "Move",
      "Rectangle",
      "Arrow",
      "Brush",
      "Mosaic",
      "Text",
      "Undo",
      "Clear",
      "LongScreenshot",
      "Gif",
      "Redraw",
      "Pin",
      "Ocr",
      "Translate",
      "Save",
      "Cancel",
      "Copy",
    ];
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

  internal static BitmapSource GetOutputImage(BitmapSource baseImage, ScreenshotAnnotationSession? session)
  {
    return session is null || session.Operations.Count == 0
      ? baseImage
      : ScreenshotAnnotationRenderer.RenderComposite(baseImage, session);
  }

  internal static EditModeState CreateEditModeState(WinRect selectedRegion, Rect selectionBounds)
  {
    var annotationSession = new ScreenshotAnnotationSession(
      new WpfSize(selectedRegion.Width, selectedRegion.Height),
      new RectangleGeometry(new Rect(0, 0, selectedRegion.Width, selectedRegion.Height)));
    annotationSession.SetActiveTool(ScreenshotAnnotationTool.None);

    return new EditModeState(
      IsEditMode: true,
      IsAnnotating: false,
      SelectedRegion: selectedRegion,
      SelectionBounds: selectionBounds,
      AnnotationSession: annotationSession);
  }

  internal static EditModeState ResetEditModeState(EditModeState _)
  {
    return new EditModeState(
      IsEditMode: false,
      IsAnnotating: false,
      SelectedRegion: WinRect.Empty,
      SelectionBounds: Rect.Empty,
      AnnotationSession: null);
  }

  internal static EditModeState AdjustEditModeSelection(
    EditModeState state,
    WinRect selectedRegion,
    Rect selectionBounds,
    SelectionAdjustmentKind kind)
  {
    var annotationOffset = kind == SelectionAdjustmentKind.Move
      ? new Vector()
      : new Vector(state.SelectedRegion.Left - selectedRegion.Left, state.SelectedRegion.Top - selectedRegion.Top);
    state.AnnotationSession?.ResizeCanvas(new WpfSize(selectedRegion.Width, selectedRegion.Height), annotationOffset);

    return state with
    {
      SelectedRegion = selectedRegion,
      SelectionBounds = selectionBounds,
      IsAnnotating = false
    };
  }

  internal static EditModeState DiscardAnnotationsForLongScreenshot(EditModeState state)
  {
    state.AnnotationSession?.ClearAnnotations();
    return state with { IsAnnotating = false };
  }

  internal static bool CanBeginEditAnnotation(bool isEditMode, ScreenshotAnnotationSession? session, bool isWithinEditSurface)
  {
    return isEditMode &&
           isWithinEditSurface &&
           session is not null &&
           session.ActiveTool != ScreenshotAnnotationTool.None;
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

  private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    // Don't start a new selection if the user clicked on the toolbar or OCR panel.
    if ((ToolbarContainer.Visibility == Visibility.Visible &&
         IsDescendant(ToolbarContainer, e.OriginalSource as DependencyObject)) ||
        (OcrResultPanel.Visibility == Visibility.Visible &&
         IsDescendant(OcrResultPanel, e.OriginalSource as DependencyObject)))
    {
      return;
    }

    if (_isEditMode)
    {
      var originalSource = e.OriginalSource as DependencyObject;
      var isWithinEditSurface = IsDescendant(EditSurface, originalSource);
      var isTextBoxVisible = AnnotationTextBox.Visibility == Visibility.Visible;
      var isTextBoxClick = isTextBoxVisible &&
                           IsDescendant(AnnotationTextBox, originalSource);
      if (isTextBoxClick)
      {
        return;
      }

      if (isTextBoxVisible)
      {
        CommitTextAnnotation();
      }

      // 1. Selection edge/corner resize always takes priority.
      var resizeAdjustment = HitTestSelectionAdjustment(
        _selectionBounds,
        e.GetPosition(SelectionCanvas),
        SelectionResizeHandleSizeDip,
        SelectionMoveBorderToleranceDip,
        moveSelection: false);
      if (resizeAdjustment != SelectionAdjustmentKind.None)
      {
        ClearSelectedAnnotation();
        BeginSelectionAdjustment(resizeAdjustment, e.GetPosition(SelectionCanvas));
        return;
      }

      // 2. Spacebar + drag inside selection moves the selection even while a drawing tool is active.
      if (Keyboard.IsKeyDown(Key.Space) && _selectionBounds.Contains(e.GetPosition(SelectionCanvas)))
      {
        ClearSelectedAnnotation();
        BeginSelectionAdjustment(SelectionAdjustmentKind.Move, e.GetPosition(SelectionCanvas));
        return;
      }

      // 3. Select / Move mode (ActiveTool == None):
      //    Hit existing annotation -> select/drag (or double-click text to edit wording);
      //    Hit blank interior -> double-click copies, single-click drags selection region.
      if (_annotationSession?.ActiveTool == ScreenshotAnnotationTool.None)
      {
        if (isWithinEditSurface)
        {
          var editPoint = e.GetPosition(EditSurface);
          if (e.ClickCount == 2)
          {
            if (TryBeginTextAnnotationReEdit(editPoint))
            {
              return;
            }

            TriggerQuickCopyAndClose();
            return;
          }

          if (TryBeginAnnotationDrag(editPoint))
          {
            return;
          }
        }

        ClearSelectedAnnotation();
        if (_selectionBounds.Contains(e.GetPosition(SelectionCanvas)))
        {
          BeginSelectionAdjustment(SelectionAdjustmentKind.Move, e.GetPosition(SelectionCanvas));
        }

        return;
      }

      // 4. Drawing mode (Rectangle / Arrow / Brush / Mosaic / Text):
      //    Never hijacked by existing annotations so overlapping strokes and text inside rectangles work smoothly.
      ClearSelectedAnnotation();
      if (!CanBeginEditAnnotation(_isEditMode, _annotationSession, isWithinEditSurface))
      {
        return;
      }

      if (_annotationSession?.ActiveTool == ScreenshotAnnotationTool.Text)
      {
        BeginTextAnnotation(e.GetPosition(EditSurface));
        return;
      }

      BeginAnnotation(e.GetPosition(EditSurface));
      return;
    }

    _startPointPx = GetCursorPositionPx(e);
    _startPoint = CreateOverlayPointFromScreenPixel(_startPointPx);
    _isSelecting = true;
    _hasDraggedSelection = false;

    OverlayHint.Visibility = Visibility.Collapsed;
    CaptureEdgeRing.Visibility = Visibility.Collapsed;
    ToolbarContainer.Visibility = Visibility.Collapsed;

    if (_hoveredWindowRectPx is null)
    {
      SelectionRect.Visibility = Visibility.Visible;
      Canvas.SetLeft(SelectionRect, _startPoint.X);
      Canvas.SetTop(SelectionRect, _startPoint.Y);
      SelectionRect.Width = 0;
      SelectionRect.Height = 0;
    }

    CaptureMouse();
  }

  private void ToolbarGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (!_isEditMode || ToolbarContainer.Visibility != Visibility.Visible)
    {
      return;
    }

    _isDraggingToolbar = true;
    _toolbarDragStartPoint = e.GetPosition(SelectionCanvas);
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
    _ocrPanelDragStartPoint = e.GetPosition(SelectionCanvas);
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
      var current = e.GetPosition(SelectionCanvas);
      var delta = current - _ocrPanelDragStartPoint;
      var panelWidth = OcrResultPanel.ActualWidth > 0 ? OcrResultPanel.ActualWidth : OcrResultPanel.Width;
      var panelHeight = OcrResultPanel.ActualHeight > 0 ? OcrResultPanel.ActualHeight : 220;
      var clampedX = Math.Clamp(_ocrPanelDragStartPosition.X + delta.X, 8, Math.Max(8, Width - panelWidth - 8));
      var clampedY = Math.Clamp(_ocrPanelDragStartPosition.Y + delta.Y, 8, Math.Max(8, Height - panelHeight - 8));
      _manualOcrPanelPosition = new WpfPoint(clampedX, clampedY);
      Canvas.SetLeft(OcrResultPanel, clampedX);
      Canvas.SetTop(OcrResultPanel, clampedY);
      return;
    }

    if (_isDraggingToolbar)
    {
      var current = e.GetPosition(SelectionCanvas);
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

    if (_isAdjustingSelection)
    {
      UpdateSelectionAdjustment(e.GetPosition(SelectionCanvas));
      return;
    }

    if (_isDraggingAnnotation)
    {
      UpdateAnnotationDrag(e.GetPosition(EditSurface));
      return;
    }

    if (_isAnnotating)
    {
      UpdateAnnotationPreview(e.GetPosition(EditSurface));
      return;
    }

    if (!_isSelecting)
    {
      if (_isEditMode)
      {
        UpdateSelectionAdjustmentCursor(e.GetPosition(SelectionCanvas));
      }
      else
      {
        var hoverPx = GetCursorPositionPx(e);
        UpdateHoveredWindowHighlight(hoverPx);
        UpdateCursorLoupe(e.GetPosition(SelectionCanvas), hoverPx);
      }

      return;
    }

    var currentPointPx = GetCursorPositionPx(e);
    if (!_hasDraggedSelection)
    {
      if (Math.Abs(currentPointPx.X - _startPointPx.X) < WindowClickDragThresholdPx &&
          Math.Abs(currentPointPx.Y - _startPointPx.Y) < WindowClickDragThresholdPx)
      {
        UpdateCursorLoupe(e.GetPosition(SelectionCanvas), currentPointPx);
        return;
      }

      _hasDraggedSelection = true;
      _hoveredWindowRectPx = null;
      SelectionRect.Visibility = Visibility.Visible;
    }

    var selectionBounds = CreateSelectionBoundsFromCursorPixels(_startPointPx, currentPointPx);
    var x = selectionBounds.X;
    var y = selectionBounds.Y;
    var width = selectionBounds.Width;
    var height = selectionBounds.Height;

    Canvas.SetLeft(SelectionRect, x);
    Canvas.SetTop(SelectionRect, y);
    SelectionRect.Width = width;
    SelectionRect.Height = height;

    UpdateDarkOverlay(new Rect(x, y, width, height));

    var previewRegion = CreatePixelSelectionRegion(selectionBounds);
    SizeText.Text = $"{previewRegion.Width} x {previewRegion.Height}";
    SizeIndicator.Visibility = Visibility.Visible;

    Canvas.SetLeft(SizeIndicator, x);
    Canvas.SetTop(SizeIndicator, y > 30 ? y - 28 : y + 8);
    UpdateCursorLoupe(e.GetPosition(SelectionCanvas), currentPointPx);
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

    if (_isAdjustingSelection)
    {
      EndSelectionAdjustment(e.GetPosition(SelectionCanvas));
      return;
    }

    if (_isDraggingAnnotation)
    {
      EndAnnotationDrag();
      return;
    }

    if (_isAnnotating)
    {
      CommitAnnotation(e.GetPosition(EditSurface));
      return;
    }

    if (!_isSelecting)
    {
      return;
    }

    _isSelecting = false;
    ReleaseMouseCapture();

    var currentPointPx = GetCursorPositionPx(e);
    Rect selectionBounds;
    WinRect resolvedRegion;

    if (!_hasDraggedSelection && _hoveredWindowRectPx is { Width: >= 10, Height: >= 10 } hoveredWindow)
    {
      selectionBounds = CreateSelectionBoundsFromScreenPixels(
        new DrawingPoint(hoveredWindow.Left, hoveredWindow.Top),
        new DrawingPoint(hoveredWindow.Right, hoveredWindow.Bottom),
        _metrics.VirtualScreenPx,
        _metrics.DpiScaleX,
        _metrics.DpiScaleY);
      resolvedRegion = hoveredWindow;
      _hoveredWindowRectPx = null;
    }
    else
    {
      selectionBounds = CreateSelectionBoundsFromCursorPixels(_startPointPx, currentPointPx);
      var width = selectionBounds.Width;
      var height = selectionBounds.Height;

      if (width < 10 || height < 10)
      {
        SelectionRect.Visibility = Visibility.Collapsed;
        OverlayHint.Visibility = Visibility.Visible;
        SizeIndicator.Visibility = Visibility.Collapsed;
        UpdateDarkOverlay(null);
        return;
      }

      resolvedRegion = CreatePixelSelectionRegion(selectionBounds);
    }

    HideCursorLoupe();
    _selectedRegion = resolvedRegion;
    if (_lookupResult is not null)
    {
      AddLookupSelection(selectionBounds, _selectedRegion);
      return;
    }

    EnterEditMode(selectionBounds);
  }

  private WinRect CreatePixelSelectionRegion(Rect selectionBounds)
  {
    var backgroundDisplayBounds = GetDisplayedElementBounds(BackgroundImage);
    if (_capturedScreen is not null && backgroundDisplayBounds.Width > 0 && backgroundDisplayBounds.Height > 0)
    {
      return CreatePixelSelectionRegionFromDisplayedElement(
        selectionBounds,
        backgroundDisplayBounds,
        _metrics.VirtualScreenPx,
        new WpfSize(_capturedScreen.PixelWidth, _capturedScreen.PixelHeight));
    }

    return CreatePixelSelectionRegionFromSelectionBounds(
      selectionBounds,
      _metrics.VirtualScreenPx,
      _metrics.DpiScaleX,
      _metrics.DpiScaleY);
  }

  internal static WinRect CreatePixelSelectionRegionFromSelectionBounds(
    Rect selectionBoundsDip,
    WinRect virtualScreenPx,
    double dpiScaleX,
    double dpiScaleY)
  {
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;
    var left = virtualScreenPx.Left + (int)Math.Floor(selectionBoundsDip.Left * safeDpiScaleX);
    var top = virtualScreenPx.Top + (int)Math.Floor(selectionBoundsDip.Top * safeDpiScaleY);
    var right = virtualScreenPx.Left + (int)Math.Ceiling(selectionBoundsDip.Right * safeDpiScaleX);
    var bottom = virtualScreenPx.Top + (int)Math.Ceiling(selectionBoundsDip.Bottom * safeDpiScaleY);

    return new WinRect(
      left,
      top,
      Math.Max(1, right - left),
      Math.Max(1, bottom - top));
  }

  internal static WinRect CreatePixelSelectionRegionFromDisplayedBackground(
    Rect selectionBoundsDip,
    WinRect virtualScreenPx,
    WpfSize capturedPixelSize,
    WpfSize backgroundDisplaySizeDip)
  {
    return CreatePixelSelectionRegionFromDisplayedElement(
      selectionBoundsDip,
      new Rect(0, 0, backgroundDisplaySizeDip.Width, backgroundDisplaySizeDip.Height),
      virtualScreenPx,
      capturedPixelSize);
  }

  internal static WinRect CreatePixelSelectionRegionFromDisplayedElement(
    Rect selectionBoundsDip,
    Rect displayedElementBoundsDip,
    WinRect virtualScreenPx,
    WpfSize capturedPixelSize)
  {
    var safeDisplayWidth = displayedElementBoundsDip.Width <= 0 ? 1.0 : displayedElementBoundsDip.Width;
    var safeDisplayHeight = displayedElementBoundsDip.Height <= 0 ? 1.0 : displayedElementBoundsDip.Height;
    var scaleX = Math.Max(1, capturedPixelSize.Width) / safeDisplayWidth;
    var scaleY = Math.Max(1, capturedPixelSize.Height) / safeDisplayHeight;

    var localLeft = Math.Clamp(selectionBoundsDip.Left - displayedElementBoundsDip.Left, 0, safeDisplayWidth);
    var localTop = Math.Clamp(selectionBoundsDip.Top - displayedElementBoundsDip.Top, 0, safeDisplayHeight);
    var localRight = Math.Clamp(selectionBoundsDip.Right - displayedElementBoundsDip.Left, 0, safeDisplayWidth);
    var localBottom = Math.Clamp(selectionBoundsDip.Bottom - displayedElementBoundsDip.Top, 0, safeDisplayHeight);

    var left = virtualScreenPx.Left + (int)Math.Floor(localLeft * scaleX);
    var top = virtualScreenPx.Top + (int)Math.Floor(localTop * scaleY);
    var right = virtualScreenPx.Left + (int)Math.Ceiling(localRight * scaleX);
    var bottom = virtualScreenPx.Top + (int)Math.Ceiling(localBottom * scaleY);

    return new WinRect(
      left,
      top,
      Math.Max(1, right - left),
      Math.Max(1, bottom - top));
  }

  internal static Rect CreateSelectionBoundsFromScreenPixels(
    DrawingPoint startPx,
    DrawingPoint currentPx,
    WinRect virtualScreenPx,
    double dpiScaleX,
    double dpiScaleY)
  {
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;
    var normalizedPx = CreatePixelSelectionRegionFromScreenPixels(startPx, currentPx, virtualScreenPx);

    return new Rect(
      (normalizedPx.Left - virtualScreenPx.Left) / safeDpiScaleX,
      (normalizedPx.Top - virtualScreenPx.Top) / safeDpiScaleY,
      normalizedPx.Width / safeDpiScaleX,
      normalizedPx.Height / safeDpiScaleY);
  }

  internal static WinRect CreatePixelSelectionRegionFromScreenPixels(
    DrawingPoint startPx,
    DrawingPoint currentPx,
    WinRect virtualScreenPx)
  {
    var leftBoundary = virtualScreenPx.Left;
    var topBoundary = virtualScreenPx.Top;
    var rightBoundary = virtualScreenPx.Right;
    var bottomBoundary = virtualScreenPx.Bottom;

    var startX = Math.Clamp(startPx.X, leftBoundary, rightBoundary);
    var startY = Math.Clamp(startPx.Y, topBoundary, bottomBoundary);
    var currentX = Math.Clamp(currentPx.X, leftBoundary, rightBoundary);
    var currentY = Math.Clamp(currentPx.Y, topBoundary, bottomBoundary);

    var left = Math.Min(startX, currentX);
    var top = Math.Min(startY, currentY);
    var right = Math.Max(startX, currentX);
    var bottom = Math.Max(startY, currentY);

    return new WinRect(
      left,
      top,
      Math.Max(1, right - left),
      Math.Max(1, bottom - top));
  }

  internal static WpfSize CreateBackgroundImageSizeDip(BitmapSource capturedScreen, double dpiScaleX, double dpiScaleY)
  {
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    return new WpfSize(
      Math.Max(1, capturedScreen.PixelWidth / safeDpiScaleX),
      Math.Max(1, capturedScreen.PixelHeight / safeDpiScaleY));
  }

  internal static Rect CreateOverlayBoundsDip(WinRect virtualScreenPx, double dpiScaleX, double dpiScaleY)
  {
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    return new Rect(
      virtualScreenPx.Left / safeDpiScaleX,
      virtualScreenPx.Top / safeDpiScaleY,
      Math.Max(1, virtualScreenPx.Width / safeDpiScaleX),
      Math.Max(1, virtualScreenPx.Height / safeDpiScaleY));
  }

  internal static WinRect CreateVirtualScreenPixelBounds(
    double leftDip,
    double topDip,
    double widthDip,
    double heightDip,
    double dpiScaleX,
    double dpiScaleY)
  {
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    return new WinRect(
      (int)Math.Round(leftDip * safeDpiScaleX),
      (int)Math.Round(topDip * safeDpiScaleY),
      Math.Max(1, (int)Math.Round(widthDip * safeDpiScaleX)),
      Math.Max(1, (int)Math.Round(heightDip * safeDpiScaleY)));
  }

  internal static OverlayPresentation CreateOverlayPresentation(
    WinRect virtualScreenPx,
    WpfSize capturedPixelSize,
    double dpiScaleX,
    double dpiScaleY)
  {
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;
    return new OverlayPresentation(
      CreateOverlayBoundsDip(virtualScreenPx, dpiScaleX, dpiScaleY),
      new WpfSize(
        Math.Max(1, capturedPixelSize.Width / safeDpiScaleX),
        Math.Max(1, capturedPixelSize.Height / safeDpiScaleY)));
  }

  internal static OverlayMetrics CreateOverlayMetrics(
    WinRect virtualScreenPx,
    WpfSize capturedPixelSize,
    double dpiScaleX,
    double dpiScaleY)
  {
    var presentation = CreateOverlayPresentation(virtualScreenPx, capturedPixelSize, dpiScaleX, dpiScaleY);
    var safeDpiScaleX = dpiScaleX <= 0 ? 1.0 : dpiScaleX;
    var safeDpiScaleY = dpiScaleY <= 0 ? 1.0 : dpiScaleY;

    return new OverlayMetrics(
      virtualScreenPx,
      safeDpiScaleX,
      safeDpiScaleY,
      presentation.OverlayBoundsDip,
      presentation.BackgroundSizeDip);
  }

  internal static DpiScale CreateSelectionDpiScale(
    WinRect selectedRegion,
    Rect selectionBoundsDip,
    double fallbackDpiScaleX,
    double fallbackDpiScaleY)
  {
    var safeFallbackX = fallbackDpiScaleX <= 0 ? 1.0 : fallbackDpiScaleX;
    var safeFallbackY = fallbackDpiScaleY <= 0 ? 1.0 : fallbackDpiScaleY;
    var scaleX = selectionBoundsDip.Width > 0
      ? selectedRegion.Width / selectionBoundsDip.Width
      : safeFallbackX;
    var scaleY = selectionBoundsDip.Height > 0
      ? selectedRegion.Height / selectionBoundsDip.Height
      : safeFallbackY;

    return new DpiScale(
      scaleX > 0 ? scaleX : safeFallbackX,
      scaleY > 0 ? scaleY : safeFallbackY);
  }

  internal static SelectionAdjustmentKind HitTestSelectionAdjustment(
    Rect selectionBoundsDip,
    WpfPoint pointDip,
    double handleSizeDip,
    double borderToleranceDip,
    bool moveSelection = false)
  {
    if (selectionBoundsDip.IsEmpty || selectionBoundsDip.Width <= 0 || selectionBoundsDip.Height <= 0)
    {
      return SelectionAdjustmentKind.None;
    }

    var halfHandle = Math.Max(1, handleSizeDip) / 2.0;
    var centerX = selectionBoundsDip.Left + selectionBoundsDip.Width / 2.0;
    var centerY = selectionBoundsDip.Top + selectionBoundsDip.Height / 2.0;

    if (IsWithinHandle(pointDip, new WpfPoint(selectionBoundsDip.Left, selectionBoundsDip.Top), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeTopLeft;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(centerX, selectionBoundsDip.Top), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeTop;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(selectionBoundsDip.Right, selectionBoundsDip.Top), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeTopRight;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(selectionBoundsDip.Right, centerY), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeRight;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(selectionBoundsDip.Right, selectionBoundsDip.Bottom), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeBottomRight;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(centerX, selectionBoundsDip.Bottom), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeBottom;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(selectionBoundsDip.Left, selectionBoundsDip.Bottom), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeBottomLeft;
    }

    if (IsWithinHandle(pointDip, new WpfPoint(selectionBoundsDip.Left, centerY), halfHandle))
    {
      return SelectionAdjustmentKind.ResizeLeft;
    }

    var safeTolerance = Math.Max(1, borderToleranceDip);
    var withinHorizontalRange = pointDip.X >= selectionBoundsDip.Left - safeTolerance &&
                                pointDip.X <= selectionBoundsDip.Right + safeTolerance;
    var withinVerticalRange = pointDip.Y >= selectionBoundsDip.Top - safeTolerance &&
                              pointDip.Y <= selectionBoundsDip.Bottom + safeTolerance;
    var nearLeft = withinVerticalRange && Math.Abs(pointDip.X - selectionBoundsDip.Left) <= safeTolerance;
    var nearRight = withinVerticalRange && Math.Abs(pointDip.X - selectionBoundsDip.Right) <= safeTolerance;
    var nearTop = withinHorizontalRange && Math.Abs(pointDip.Y - selectionBoundsDip.Top) <= safeTolerance;
    var nearBottom = withinHorizontalRange && Math.Abs(pointDip.Y - selectionBoundsDip.Bottom) <= safeTolerance;

    return (nearLeft, nearTop, nearRight, nearBottom) switch
    {
      (true, true, _, _) => SelectionAdjustmentKind.ResizeTopLeft,
      (_, true, true, _) => SelectionAdjustmentKind.ResizeTopRight,
      (_, _, true, true) => SelectionAdjustmentKind.ResizeBottomRight,
      (true, _, _, true) => SelectionAdjustmentKind.ResizeBottomLeft,
      (true, _, _, _) => SelectionAdjustmentKind.ResizeLeft,
      (_, true, _, _) => SelectionAdjustmentKind.ResizeTop,
      (_, _, true, _) => SelectionAdjustmentKind.ResizeRight,
      (_, _, _, true) => SelectionAdjustmentKind.ResizeBottom,
      _ when moveSelection && selectionBoundsDip.Contains(pointDip) => SelectionAdjustmentKind.Move,
      _ => SelectionAdjustmentKind.None,
    };
  }

  internal static Rect ApplySelectionAdjustment(
    SelectionAdjustmentKind kind,
    Rect originalBoundsDip,
    Vector deltaDip,
    WpfSize overlaySizeDip,
    double minSizeDip)
  {
    if (kind == SelectionAdjustmentKind.None || originalBoundsDip.IsEmpty)
    {
      return originalBoundsDip;
    }

    var overlayWidth = Math.Max(1, overlaySizeDip.Width);
    var overlayHeight = Math.Max(1, overlaySizeDip.Height);
    var safeMinWidth = Math.Min(Math.Max(1, minSizeDip), overlayWidth);
    var safeMinHeight = Math.Min(Math.Max(1, minSizeDip), overlayHeight);

    if (kind == SelectionAdjustmentKind.Move)
    {
      var width = Math.Min(originalBoundsDip.Width, overlayWidth);
      var height = Math.Min(originalBoundsDip.Height, overlayHeight);
      var left = Math.Clamp(originalBoundsDip.Left + deltaDip.X, 0, Math.Max(0, overlayWidth - width));
      var top = Math.Clamp(originalBoundsDip.Top + deltaDip.Y, 0, Math.Max(0, overlayHeight - height));
      return new Rect(left, top, width, height);
    }

    var leftEdge = Math.Clamp(originalBoundsDip.Left, 0, overlayWidth);
    var topEdge = Math.Clamp(originalBoundsDip.Top, 0, overlayHeight);
    var rightEdge = Math.Clamp(originalBoundsDip.Right, 0, overlayWidth);
    var bottomEdge = Math.Clamp(originalBoundsDip.Bottom, 0, overlayHeight);

    if (AdjustsLeft(kind))
    {
      leftEdge = Math.Clamp(originalBoundsDip.Left + deltaDip.X, 0, originalBoundsDip.Right - safeMinWidth);
    }

    if (AdjustsRight(kind))
    {
      rightEdge = Math.Clamp(originalBoundsDip.Right + deltaDip.X, originalBoundsDip.Left + safeMinWidth, overlayWidth);
    }

    if (AdjustsTop(kind))
    {
      topEdge = Math.Clamp(originalBoundsDip.Top + deltaDip.Y, 0, originalBoundsDip.Bottom - safeMinHeight);
    }

    if (AdjustsBottom(kind))
    {
      bottomEdge = Math.Clamp(originalBoundsDip.Bottom + deltaDip.Y, originalBoundsDip.Top + safeMinHeight, overlayHeight);
    }

    return new Rect(
      leftEdge,
      topEdge,
      Math.Max(safeMinWidth, rightEdge - leftEdge),
      Math.Max(safeMinHeight, bottomEdge - topEdge));
  }

  internal static bool ShouldRefreshSelectionPreviewAfterBoundsChange(Rect previousBoundsDip, Rect currentBoundsDip)
  {
    return previousBoundsDip != currentBoundsDip;
  }

  internal static WinRect CreateMovedPixelSelectionRegion(WinRect originalRegion, WinRect candidateRegion, WinRect virtualScreenPx)
  {
    return new WinRect(
      Math.Clamp(candidateRegion.Left, virtualScreenPx.Left, virtualScreenPx.Right - originalRegion.Width),
      Math.Clamp(candidateRegion.Top, virtualScreenPx.Top, virtualScreenPx.Bottom - originalRegion.Height),
      originalRegion.Width,
      originalRegion.Height);
  }

  internal static DpiScale ResolveOverlayDpiScale(
    DpiScale? windowRenderDpi,
    DpiScale virtualBoundsDpi)
  {
    if (windowRenderDpi is { DpiScaleX: > 0, DpiScaleY: > 0 } renderDpi &&
        double.IsFinite(renderDpi.DpiScaleX) &&
        double.IsFinite(renderDpi.DpiScaleY))
    {
      return renderDpi;
    }

    var safeX = double.IsFinite(virtualBoundsDpi.DpiScaleX) && virtualBoundsDpi.DpiScaleX > 0 ? virtualBoundsDpi.DpiScaleX : 1.0;
    var safeY = double.IsFinite(virtualBoundsDpi.DpiScaleY) && virtualBoundsDpi.DpiScaleY > 0 ? virtualBoundsDpi.DpiScaleY : 1.0;
    return new DpiScale(safeX, safeY);
  }

  private void PrepareInitialLayoutBeforeShow()
  {
    ApplyOverlayLayout(_capturedScreen);
    PositionOverlayHintOnCursorMonitor();
    UpdateDarkOverlay(null);
  }

  private void ApplyOverlayLayout(BitmapSource? capturedScreen, DpiScale? explicitDpi = null)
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
        // Position the native window at exact physical target pixel bounds first so
        // Windows resolves the true window DPI on mixed-DPI multi-monitor configurations
        // without accidentally showing a hidden/pre-warmed handle.
        ScreenMetricsService.PositionWindowAtPixelBounds(this, _virtualScreenPx, showWindow: IsVisible);
      }

      var dpi = explicitDpi ?? GetActiveOverlayDpiScale(_virtualScreenPx);
      InitializeOverlayMetrics(capturedScreen, dpi);

      Width = _metrics.OverlayBoundsDip.Width;
      Height = _metrics.OverlayBoundsDip.Height;

      if (hasHandle)
      {
        ScreenMetricsService.PositionWindowAtPixelBounds(this, _virtualScreenPx, showWindow: IsVisible);
      }
      else
      {
        Left = _metrics.OverlayBoundsDip.Left;
        Top = _metrics.OverlayBoundsDip.Top;
      }

      ApplyBackgroundImage(capturedScreen);
    }
    finally
    {
      _isSyncingOverlayBounds = false;
    }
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
    return ResolveOverlayDpiScale(renderDpi, boundsDpi);
  }

  private void InitializeOverlayMetrics(BitmapSource? capturedScreen, DpiScale? resolvedDpi = null)
  {
    _virtualScreenPx = ResolveOverlayTargetBoundsPx();
    var dpi = resolvedDpi ?? GetActiveOverlayDpiScale(_virtualScreenPx);
    var capturedPixelSize = capturedScreen is null
      ? new WpfSize(_virtualScreenPx.Width, _virtualScreenPx.Height)
      : new WpfSize(capturedScreen.PixelWidth, capturedScreen.PixelHeight);

    _metrics = CreateOverlayMetrics(_virtualScreenPx, capturedPixelSize, dpi.DpiScaleX, dpi.DpiScaleY);
    _dpiScaleX = _metrics.DpiScaleX;
    _dpiScaleY = _metrics.DpiScaleY;
  }

  private void RefreshOverlayDarkening()
  {
    if (_isSelecting)
    {
      UpdateDarkOverlay(new Rect(Canvas.GetLeft(SelectionRect), Canvas.GetTop(SelectionRect), SelectionRect.Width, SelectionRect.Height));
    }
    else if (_isEditMode && !_selectionBounds.IsEmpty)
    {
      UpdateDarkOverlay(_selectionBounds);
    }
    else
    {
      UpdateDarkOverlay(null);
    }
  }

  private DpiScale GetCurrentSelectionDpiScale()
  {
    return CreateSelectionDpiScale(_selectedRegion, _selectionBounds, _metrics.DpiScaleX, _metrics.DpiScaleY);
  }

  private DrawingPoint GetCursorPositionPx(WpfMouseEventArgs e)
  {
    // Use the position attached to the input event: a fast drag may already have
    // moved the system cursor by the time WPF handles its button-down event.
    var overlayPoint = e.GetPosition(this);
    var pixelPoint = CreatePixelSelectionRegion(new Rect(overlayPoint, new WpfSize(0, 0)));
    return new DrawingPoint(pixelPoint.Left, pixelPoint.Top);
  }

  private WpfPoint CreateOverlayPointFromScreenPixel(DrawingPoint pointPx)
  {
    return new WpfPoint(
      (pointPx.X - _metrics.VirtualScreenPx.Left) / _metrics.DpiScaleX,
      (pointPx.Y - _metrics.VirtualScreenPx.Top) / _metrics.DpiScaleY);
  }

  private Rect CreateSelectionBoundsFromCursorPixels(DrawingPoint startPx, DrawingPoint currentPx)
  {
    return CreateSelectionBoundsFromScreenPixels(
      startPx,
      currentPx,
      _metrics.VirtualScreenPx,
      _metrics.DpiScaleX,
      _metrics.DpiScaleY);
  }

  private void OnMouseDown(object sender, MouseButtonEventArgs e)
  {
    if (_lookupResult is not null)
    {
      if (e.ChangedButton == MouseButton.Right)
        Close();
      return;
    }

    if (e.ChangedButton == MouseButton.Middle && _selectedRegion.Width > 0)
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
    if (_lookupResult is not null)
    {
      HandleLookupSelectionKey(e);
      return;
    }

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

    if (!_isEditMode && _hasSampledColor && e.Key == Key.C &&
        Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
    {
      e.Handled = true;
      CopySampledColor(asRgb: Keyboard.Modifiers == ModifierKeys.Shift);
      return;
    }

    if (_isEditMode && e.Key == Key.T && Keyboard.Modifiers == ModifierKeys.None &&
        _selectedRegion.Width > 0 && _onTranslateImageRequested is not null)
    {
      e.Handled = true;
      TranslateSelectionAndClose();
      return;
    }

    if (ShouldTriggerOcrShortcut(e.Key, Keyboard.Modifiers, _selectedRegion.Width > 0))
    {
      e.Handled = true;
      TriggerOcrAndMaybeClose();
      return;
    }

    if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _selectedRegion.Width > 0)
    {
      e.Handled = true;
      TriggerQuickCopyAndClose();
      return;
    }

    if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _selectedRegion.Width > 0)
    {
      e.Handled = true;
      TriggerSaveAndMaybeClose();
      return;
    }

    if ((e.Key == Key.Delete || e.Key == Key.Back) && HasSelectedAnnotation())
    {
      e.Handled = true;
      DeleteSelectedAnnotation();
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
    else if (e.Key == Key.Enter && _selectedRegion.Width > 0)
    {
      e.Handled = true;
      TriggerQuickCopyAndClose();
    }
  }

  private void OnSelectionMoveKeyChanged(object sender, WpfKeyEventArgs e)
  {
    if (e.Key != Key.Space || !_isEditMode || AnnotationTextBox.IsKeyboardFocusWithin || OcrResultTextBox.IsKeyboardFocusWithin)
    {
      return;
    }

    UpdateSelectionAdjustmentCursor(Mouse.GetPosition(SelectionCanvas));
    e.Handled = true;
  }

  internal static Rect CalculateClampedCutoutRect(Rect overlayBounds, Rect? selection)
  {
    if (!selection.HasValue || selection.Value.Width <= 0 || selection.Value.Height <= 0 || overlayBounds.IsEmpty)
    {
      return Rect.Empty;
    }

    var clipped = Rect.Intersect(overlayBounds, selection.Value);
    return clipped.IsEmpty || clipped.Width <= 0 || clipped.Height <= 0 ? Rect.Empty : clipped;
  }

  internal static bool ShouldShowDarkOverlay(int lookupSelectionCount, Rect cutout)
  {
    return lookupSelectionCount > 0 || (!cutout.IsEmpty && cutout.Width > 0 && cutout.Height > 0);
  }

  internal static bool ShouldShowCaptureEdgeRing(bool isSelecting, bool isEditMode, int lookupSelectionCount)
  {
    return !isSelecting && !isEditMode && lookupSelectionCount == 0;
  }

  private void UpdateDarkOverlay(Rect? selection)
  {
    var overlayWidth = double.IsFinite(Width) && Width > 0 ? Width : _metrics.OverlayBoundsDip.Width;
    var overlayHeight = double.IsFinite(Height) && Height > 0 ? Height : _metrics.OverlayBoundsDip.Height;
    var fullBounds = new Rect(0, 0, Math.Max(0, overlayWidth), Math.Max(0, overlayHeight));

    CaptureEdgeRing.Visibility = ShouldShowCaptureEdgeRing(_isSelecting, _isEditMode, _lookupSelections.Count)
      ? Visibility.Visible
      : Visibility.Collapsed;

    if (_lookupSelections.Count > 0)
    {
      var fullRect = new RectangleGeometry(fullBounds);
      DarkOverlay.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, GetLookupSelectionGeometry(selection));
      DarkOverlay.Visibility = Visibility.Visible;
      return;
    }

    var cutout = CalculateClampedCutoutRect(fullBounds, selection);
    if (!ShouldShowDarkOverlay(0, cutout))
    {
      // Keep the screen completely un-dimmed before a selection is dragged (QQ-style transparent entry).
      _darkOverlayFullRect.Rect = Rect.Empty;
      _darkOverlayCutoutRect.Rect = Rect.Empty;
      DarkOverlay.Visibility = Visibility.Collapsed;
      return;
    }

    // Zero-allocation EvenOdd cutout: avoids per-MouseMove CombinedGeometry CPU boolean clipping
    // and fractional-DPI tile seams.
    _darkOverlayFullRect.Rect = fullBounds;
    _darkOverlayCutoutRect.Rect = cutout;
    if (!ReferenceEquals(DarkOverlay.Data, _darkOverlaySingleSelectionGeometry))
    {
      DarkOverlay.Data = _darkOverlaySingleSelectionGeometry;
    }

    DarkOverlay.Visibility = Visibility.Visible;
  }

  private void ApplyBackgroundImage(BitmapSource? capturedScreen)
  {
    BackgroundImage.Source = capturedScreen;
    if (capturedScreen is null)
    {
      return;
    }

    BackgroundImage.Width = _metrics.BackgroundSizeDip.Width;
    BackgroundImage.Height = _metrics.BackgroundSizeDip.Height;
  }

  private BitmapSource? CropSelection() => CropSelection(_selectedRegion);

  private BitmapSource? CropSelection(WinRect region) =>
    _capturedScreen is { } image ? CropDesktopRegion(image, _metrics.VirtualScreenPx.Location, region) : null;

  internal static BitmapSource? CropDesktopRegion(BitmapSource image, DrawingPoint origin, WinRect region)
  {
    var desktop = new WinRect(origin.X, origin.Y, image.PixelWidth, image.PixelHeight);
    var crop = WinRect.Intersect(desktop, region);
    if (crop.Width <= 0 || crop.Height <= 0)
      return null;

    // Copy only the cropped pixels into a standalone frozen BitmapSource so PinWindow / OCR
    // do not keep a strong reference to the entire multi-monitor desktop capture.
    var cropRect = new Int32Rect(crop.X - origin.X, crop.Y - origin.Y, crop.Width, crop.Height);
    var bytesPerPixel = Math.Max(1, (image.Format.BitsPerPixel + 7) / 8);
    var stride = checked(crop.Width * bytesPerPixel);
    var buffer = new byte[checked(stride * crop.Height)];
    image.CopyPixels(cropRect, buffer, stride, 0);

    var detached = BitmapSource.Create(
      crop.Width,
      crop.Height,
      image.DpiX > 0 ? image.DpiX : 96.0,
      image.DpiY > 0 ? image.DpiY : 96.0,
      image.Format,
      image.Palette,
      buffer,
      stride);
    detached.Freeze();
    return detached;
  }

  private void BtnPin_Click(object sender, RoutedEventArgs e)
  {
    PinSelection();
  }

  private void BtnCopy_Click(object sender, RoutedEventArgs e)
  {
    TriggerQuickCopyAndClose();
  }

  internal static bool ShouldTriggerOcrShortcut(Key key, ModifierKeys modifiers, bool hasSelection)
  {
    return hasSelection &&
           key == Key.C &&
           modifiers == (ModifierKeys.Control | ModifierKeys.Shift);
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

  private void BtnTranslate_Click(object sender, RoutedEventArgs e)
  {
    TranslateSelectionAndClose();
  }

  private void TranslateSelectionAndClose()
  {
    if (_isClosingAction || _isClosed || _onTranslateImageRequested is null)
    {
      return;
    }

    CommitTextAnnotation();
    var output = GetCurrentOutputImage();
    if (output is null)
    {
      return;
    }

    var region = _selectedRegion;
    _isClosingAction = true;
    _onTranslateImageRequested(output, region);
    Close();
  }

  internal static string FormatColorHex(WpfColor color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

  internal static string FormatColorRgb(WpfColor color) => $"RGB({color.R}, {color.G}, {color.B})";

  internal static WpfPoint CalculateLoupePosition(WpfPoint cursorDip, WpfSize loupeSizeDip, WpfSize overlaySizeDip)
  {
    const double offset = 18;
    const double margin = 8;

    var x = cursorDip.X + offset;
    if (x + loupeSizeDip.Width + margin > overlaySizeDip.Width)
    {
      x = cursorDip.X - loupeSizeDip.Width - offset;
    }

    var y = cursorDip.Y + offset;
    if (y + loupeSizeDip.Height + margin > overlaySizeDip.Height)
    {
      y = cursorDip.Y - loupeSizeDip.Height - offset;
    }

    return new WpfPoint(
      Math.Clamp(x, margin, Math.Max(margin, overlaySizeDip.Width - loupeSizeDip.Width - margin)),
      Math.Clamp(y, margin, Math.Max(margin, overlaySizeDip.Height - loupeSizeDip.Height - margin)));
  }

  internal static bool TrySampleLoupe(
    BitmapSource source,
    DrawingPoint originPx,
    DrawingPoint cursorPx,
    int gridSize,
    byte[] dstBgra,
    out WpfColor centerColor)
  {
    centerColor = Colors.Black;
    if (source is null || gridSize <= 0 || source.PixelWidth <= 0 || source.PixelHeight <= 0)
    {
      return false;
    }

    var expectedBytes = gridSize * gridSize * 4;
    if (dstBgra.Length < expectedBytes)
    {
      return false;
    }

    Array.Clear(dstBgra, 0, expectedBytes);
    for (var i = 3; i < expectedBytes; i += 4)
    {
      dstBgra[i] = 255;
    }

    var half = gridSize / 2;
    var localCenterX = cursorPx.X - originPx.X;
    var localCenterY = cursorPx.Y - originPx.Y;
    var srcStartX = localCenterX - half;
    var srcStartY = localCenterY - half;

    var copyLeft = Math.Max(0, srcStartX);
    var copyTop = Math.Max(0, srcStartY);
    var copyRight = Math.Min(source.PixelWidth, srcStartX + gridSize);
    var copyBottom = Math.Min(source.PixelHeight, srcStartY + gridSize);
    if (copyRight <= copyLeft || copyBottom <= copyTop)
    {
      return false;
    }

    var copyW = copyRight - copyLeft;
    var copyH = copyBottom - copyTop;
    var formatted = source.Format == PixelFormats.Bgr32 || source.Format == PixelFormats.Bgra32
      ? source
      : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

    var patchStride = copyW * 4;
    var patch = new byte[patchStride * copyH];
    formatted.CopyPixels(new Int32Rect(copyLeft, copyTop, copyW, copyH), patch, patchStride, 0);

    var dstOffsetX = copyLeft - srcStartX;
    var dstOffsetY = copyTop - srcStartY;
    var dstStride = gridSize * 4;
    for (var row = 0; row < copyH; row++)
    {
      Buffer.BlockCopy(
        patch,
        row * patchStride,
        dstBgra,
        ((dstOffsetY + row) * dstStride) + (dstOffsetX * 4),
        patchStride);
    }

    var centerIdx = ((half * gridSize) + half) * 4;
    centerColor = WpfColor.FromRgb(dstBgra[centerIdx + 2], dstBgra[centerIdx + 1], dstBgra[centerIdx]);
    return true;
  }

  private void UpdateHoveredWindowHighlight(DrawingPoint cursorPx)
  {
    if (_detectedWindowRects.Count == 0 || _lookupResult is not null)
    {
      return;
    }

    var hit = WindowBoundsDetector.HitTestWindow(_detectedWindowRects, cursorPx);
    if (hit == _hoveredWindowRectPx)
    {
      return;
    }

    _hoveredWindowRectPx = hit;
    if (hit is { Width: >= 10, Height: >= 10 } windowRect)
    {
      var bounds = CreateSelectionBoundsFromScreenPixels(
        new DrawingPoint(windowRect.Left, windowRect.Top),
        new DrawingPoint(windowRect.Right, windowRect.Bottom),
        _metrics.VirtualScreenPx,
        _metrics.DpiScaleX,
        _metrics.DpiScaleY);
      Canvas.SetLeft(SelectionRect, bounds.X);
      Canvas.SetTop(SelectionRect, bounds.Y);
      SelectionRect.Width = bounds.Width;
      SelectionRect.Height = bounds.Height;
      SelectionRect.Visibility = Visibility.Visible;
      UpdateDarkOverlay(bounds);

      SizeText.Text = $"{windowRect.Width} x {windowRect.Height}";
      SizeIndicator.Visibility = Visibility.Visible;
      Canvas.SetLeft(SizeIndicator, bounds.X);
      Canvas.SetTop(SizeIndicator, bounds.Y > 30 ? bounds.Y - 28 : bounds.Y + 8);
    }
    else
    {
      SelectionRect.Visibility = Visibility.Collapsed;
      SizeIndicator.Visibility = Visibility.Collapsed;
      UpdateDarkOverlay(null);
    }
  }

  private void UpdateCursorLoupe(WpfPoint cursorDip, DrawingPoint cursorPx)
  {
    if (_capturedScreen is null || _isEditMode || _isClosed)
    {
      HideCursorLoupe();
      return;
    }

    if (!TrySampleLoupe(_capturedScreen, _metrics.VirtualScreenPx.Location, cursorPx, LoupeGridSize, _loupePixelBuffer, out var centerColor))
    {
      HideCursorLoupe();
      return;
    }

    _loupeBitmap ??= new WriteableBitmap(LoupeGridSize, LoupeGridSize, 96, 96, PixelFormats.Bgr32, null);
    _loupeBitmap.WritePixels(new Int32Rect(0, 0, LoupeGridSize, LoupeGridSize), _loupePixelBuffer, LoupeGridSize * 4, 0);
    if (!ReferenceEquals(LoupeImage.Source, _loupeBitmap))
    {
      LoupeImage.Source = _loupeBitmap;
    }

    _lastSampledColor = centerColor;
    _hasSampledColor = true;
    _loupeSwatchBrush.Color = centerColor;
    if (!ReferenceEquals(LoupeColorSwatch.Background, _loupeSwatchBrush))
    {
      LoupeColorSwatch.Background = _loupeSwatchBrush;
    }
    LoupeHexText.Text = FormatColorHex(centerColor);
    LoupeCoordText.Text = $"{cursorPx.X}, {cursorPx.Y} · {centerColor.R},{centerColor.G},{centerColor.B}";

    var loupeW = CursorLoupePanel.ActualWidth > 0 ? CursorLoupePanel.ActualWidth : CursorLoupePanel.Width;
    var loupeH = CursorLoupePanel.ActualHeight > 0 ? CursorLoupePanel.ActualHeight : 186;
    var overlayW = ActualWidth > 0 ? ActualWidth : Width;
    var overlayH = ActualHeight > 0 ? ActualHeight : Height;
    var pos = CalculateLoupePosition(cursorDip, new WpfSize(loupeW, loupeH), new WpfSize(overlayW, overlayH));
    Canvas.SetLeft(CursorLoupePanel, pos.X);
    Canvas.SetTop(CursorLoupePanel, pos.Y);
    CursorLoupePanel.Visibility = Visibility.Visible;
  }

  private void HideCursorLoupe()
  {
    CursorLoupePanel.Visibility = Visibility.Collapsed;
    _hasSampledColor = false;
  }

  private void CopySampledColor(bool asRgb)
  {
    var formatted = asRgb ? FormatColorRgb(_lastSampledColor) : FormatColorHex(_lastSampledColor);
    _ = CopyTextBestEffortAsync(formatted);
    ShowStatus(string.Format(
      LocalizationService.GetString("Screenshot_Status_ColorCopied", "Copied color {0}"),
      formatted));
  }

  private static async Task CopyTextBestEffortAsync(string text)
  {
    try
    {
      if (!await ClipboardThread.TrySetTextAsync(text))
      {
        WpfClipboard.SetText(text);
      }
    }
    catch
    {
      // Clipboard may be transiently locked.
    }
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
    OcrFeedbackText.Foreground = CreateFrozenBrush(WpfColor.FromRgb(52, 211, 153));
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

  internal void ShowOcrResultForTesting(string text)
  {
    OpenOcrPanelWithResult(text);
  }

  private void TriggerOcrAndMaybeClose() => TriggerOcrAndShowPanel();

  private async void TriggerOcrAndShowPanel()
  {
    if (_isClosingAction || _isClosed)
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
    PositionOcrPanel(_selectionBounds);

    try
    {
      string text;
      var fellBackToLocal = false;

      if (runAi)
      {
        try
        {
          text = await ExtractTextWithVisionAsync(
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
          text = await ExtractTextFromImageAsync(output, cts.Token);
        }
      }
      else
      {
        text = await ExtractTextFromImageAsync(output, cts.Token);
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
    PositionOcrPanel(_selectionBounds);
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

  internal static string GetActiveOcrActionText(string? fullText, string? selectedText)
  {
    return !string.IsNullOrWhiteSpace(selectedText)
      ? selectedText.Trim()
      : (fullText ?? string.Empty).Trim();
  }

  private void BtnOcrTranslate_Click(object sender, RoutedEventArgs e)
  {
    if (_isRunningOcr || _onOcrTranslateRequested is null)
    {
      return;
    }

    var text = GetActiveOcrActionText(OcrResultTextBox.Text, OcrResultTextBox.SelectedText);
    if (string.IsNullOrWhiteSpace(text))
    {
      return;
    }

    var region = _selectedRegion;
    Close();
    _onOcrTranslateRequested(text, region);
  }

  private void BtnOcrLookup_Click(object sender, RoutedEventArgs e)
  {
    if (_isRunningOcr || _onOcrLookupRequested is null)
    {
      return;
    }

    var text = GetActiveOcrActionText(OcrResultTextBox.Text, OcrResultTextBox.SelectedText);
    if (string.IsNullOrWhiteSpace(text))
    {
      return;
    }

    var region = _selectedRegion;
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
    OcrFeedbackText.Foreground = CreateFrozenBrush(WpfColor.FromRgb(148, 163, 184));
  }

  internal static WpfPoint CalculateOcrPanelPosition(Rect selectionBounds, WpfSize panelSize, WpfSize overlaySize)
  {
    const double margin = 12;
    const double gap = 12;
    var maxX = Math.Max(margin, overlaySize.Width - panelSize.Width - margin);
    var maxY = Math.Max(margin, overlaySize.Height - panelSize.Height - margin);

    if (selectionBounds.IsEmpty)
    {
      return new WpfPoint(maxX, margin);
    }

    // 1. Prefer right of selection
    if (selectionBounds.Right + gap + panelSize.Width <= overlaySize.Width - margin)
    {
      return new WpfPoint(selectionBounds.Right + gap, Math.Clamp(selectionBounds.Top, margin, maxY));
    }

    // 2. Fallback to left of selection
    if (selectionBounds.Left - gap - panelSize.Width >= margin)
    {
      return new WpfPoint(selectionBounds.Left - gap - panelSize.Width, Math.Clamp(selectionBounds.Top, margin, maxY));
    }

    // 3. Fallback below selection (leaving room for toolbar)
    if (selectionBounds.Bottom + 64 + panelSize.Height <= overlaySize.Height - margin)
    {
      return new WpfPoint(Math.Clamp(selectionBounds.Left, margin, maxX), selectionBounds.Bottom + 64);
    }

    // 4. Inside top-right of overlay
    return new WpfPoint(maxX, Math.Clamp(selectionBounds.Top + margin, margin, maxY));
  }

  private void PositionOcrPanel(Rect selectionBounds)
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

    var pos = CalculateOcrPanelPosition(selectionBounds, panelSize, overlaySize);
    Canvas.SetLeft(OcrResultPanel, pos.X);
    Canvas.SetTop(OcrResultPanel, pos.Y);
  }

  internal static async Task<string> ExtractBestTextFromImageAsync(
    BitmapSource image,
    AppSettings settings,
    SharedAccessService? sharedAccess,
    CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (ExtractedImageOcrCache.TryGetValue(image, out var cached) && !string.IsNullOrWhiteSpace(cached))
    {
      return cached;
    }

    var useAi = !RapidOcrModelManager.Default.IsReady && QwenLookupClient.CanUseVisionOcr(settings, sharedAccess);
    if (useAi)
    {
      try
      {
        var aiText = await ExtractTextWithVisionAsync(image, settings, sharedAccess, onProgress: null, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(aiText))
        {
          var trimmed = aiText.Trim();
          ExtractedImageOcrCache.AddOrUpdate(image, trimmed);
          return trimmed;
        }
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch
      {
        // Fall back cleanly to local OCR when Vision OCR is unavailable or times out.
      }
    }

    var localText = await ExtractTextFromImageAsync(image, ct).ConfigureAwait(false);
    if (!string.IsNullOrWhiteSpace(localText))
    {
      ExtractedImageOcrCache.AddOrUpdate(image, localText);
    }

    return localText;
  }

  internal static async Task<string> ExtractTextWithVisionAsync(
    BitmapSource image,
    AppSettings settings,
    SharedAccessService? sharedAccess,
    Action<string>? onProgress,
    CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    var frozen = image.IsFrozen ? image : (BitmapSource)image.GetAsFrozen();
    var (bytes, mediaType) = await Task.Run(() => EncodeVisionOcrImage(frozen), ct).ConfigureAwait(false);
    var client = new QwenLookupClient(SharedVisionOcrHttpClient, sharedAccess);
    return await client.ExtractTextAsync(settings.Lookup, bytes, mediaType, onProgress, ct).ConfigureAwait(false);
  }

  internal static (byte[] Bytes, string MediaType) EncodeVisionOcrImage(BitmapSource image)
  {
    const int MaxEdge = 1920;
    var prepared = image;
    var longestEdge = Math.Max(image.PixelWidth, image.PixelHeight);
    if (longestEdge > MaxEdge)
    {
      var scale = (double)MaxEdge / longestEdge;
      var scaled = new TransformedBitmap(image, new ScaleTransform(scale, scale));
      scaled.Freeze();
      prepared = scaled;
    }

    var useJpeg = (long)prepared.PixelWidth * prepared.PixelHeight >= 500_000;
    BitmapEncoder encoder = useJpeg ? new JpegBitmapEncoder { QualityLevel = 90 } : new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(prepared));
    using var stream = new MemoryStream();
    encoder.Save(stream);
    return (stream.ToArray(), useJpeg ? "image/jpeg" : "image/png");
  }

  internal static async Task<string> ExtractTextFromImageAsync(BitmapSource image, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    var frozen = image.IsFrozen ? image : (BitmapSource)image.GetAsFrozen();
    return await Task.Run(async () =>
    {
      using var bitmap = ConvertBitmapSourceToDrawingBitmap(frozen);
      return (await OcrService.Shared.RecognizeAsync(bitmap, "auto", ct)).Trim();
    }, ct);
  }

  private static System.Drawing.Bitmap ConvertBitmapSourceToDrawingBitmap(BitmapSource source)
  {
    var formatted = source.Format == PixelFormats.Bgra32
      ? source
      : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

    var width = formatted.PixelWidth;
    var height = formatted.PixelHeight;
    var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    var data = bitmap.LockBits(
      new WinRect(0, 0, width, height),
      System.Drawing.Imaging.ImageLockMode.WriteOnly,
      System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    try
    {
      formatted.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * height, data.Stride);
    }
    finally
    {
      bitmap.UnlockBits(data);
    }

    return bitmap;
  }

  private void BtnSave_Click(object sender, RoutedEventArgs e)
  {
    TriggerSaveAndMaybeClose();
  }

  private async void TriggerQuickCopyAndClose()
  {
    if (_isClosingAction)
    {
      return;
    }

    _isClosingAction = true;
    CommitTextAnnotation();
    CopySelection();
    await Task.Delay(250);
    if (!_isClosed)
    {
      Close();
    }
  }

  private async void TriggerSaveAndMaybeClose()
  {
    if (_isClosingAction)
    {
      return;
    }

    CommitTextAnnotation();
    if (!SaveSelection())
    {
      // User cancelled the SaveFileDialog: keep the screenshot overlay open so annotations aren't lost.
      Focus();
      return;
    }

    _isClosingAction = true;
    await Task.Delay(250);
    if (!_isClosed)
    {
      Close();
    }
  }

  private void BtnCancel_Click(object sender, RoutedEventArgs e)
  {
    Close();
  }

  private void BtnFreeform_Click(object sender, RoutedEventArgs e)
  {
    Close();
    _onFreeformRequested?.Invoke();
  }

  private void BtnLongScreenshot_Click(object sender, RoutedEventArgs e)
  {
    if (_selectedRegion.Width <= 0 || _selectedRegion.Height <= 0)
    {
      return;
    }

    DiscardAnnotations();
    var dpiScale = GetCurrentSelectionDpiScale();
    Close();
    _onLongScreenshotRequested?.Invoke(_selectedRegion, dpiScale.DpiScaleX, dpiScale.DpiScaleY);
  }

  private void BtnGif_Click(object sender, RoutedEventArgs e)
  {
    if (_selectedRegion.Width <= 0 || _selectedRegion.Height <= 0)
    {
      return;
    }

    DiscardAnnotations();
    var dpiScale = GetCurrentSelectionDpiScale();
    Close();
    _onGifRecordingRequested?.Invoke(_selectedRegion, dpiScale.DpiScaleX, dpiScale.DpiScaleY);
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

  private void BtnClear_Click(object sender, RoutedEventArgs e)
  {
    if (_annotationSession is null || _annotationSession.Operations.Count == 0)
    {
      return;
    }

    CommitTextAnnotation();
    _annotationSession.ClearAnnotations();
    ClearSelectedAnnotation();
    RefreshSelectedImagePreview();
    UpdateAnnotationToolbarState();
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
    e.CanExecute = _isEditMode && !_isAnnotating && !_isDraggingAnnotation && !_isAdjustingSelection &&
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

  private void BtnMove_Click(object sender, RoutedEventArgs e)
  {
    CommitTextAnnotation();
    ClearSelectedAnnotation();
    SetActiveAnnotationTool(ScreenshotAnnotationTool.None);
  }

  private void BtnRedraw_Click(object sender, RoutedEventArgs e)
  {
    ResetSelection();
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
    _onPinRequested(output, _selectedRegion, dpiScale.DpiScaleX, dpiScale.DpiScaleY);
    ShowStatus(LocalizationService.GetString("Screenshot_Status_Pinned", "Pinned to screen."));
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
    ShowStatus(LocalizationService.GetString("Screenshot_Status_Copied", "Copied."));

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

    var savedPath = SaveToFile(output);
    if (string.IsNullOrWhiteSpace(savedPath))
    {
      return false;
    }

    if (_settings.ScreenshotAutoCopy)
    {
      CopyToClipboard(output);
    }

    ShowStatus(string.Format(
      LocalizationService.GetString("Screenshot_Status_SavedTo", "Saved to: {0}"),
      savedPath));
    return true;
  }

  private void EnterEditMode(Rect selectionBounds)
  {
    HideCursorLoupe();
    ApplyEditModeState(CreateEditModeState(_selectedRegion, selectionBounds));
    _selectedImage = null;
    _manualToolbarPosition = null;
    _isClosingAction = false;
    ToolbarContainer.Visibility = Visibility.Visible;
    ToolbarContainer.Opacity = 1;
    ToolbarContainer.IsHitTestVisible = true;

    ApplySelectionBoundsVisual(selectionBounds);

    SizeIndicator.Visibility = Visibility.Collapsed;
    ClearAnnotationPreview();
    RefreshSelectedImagePreview();
    SetActiveAnnotationTool(ScreenshotAnnotationTool.None);
    PositionToolbar(selectionBounds);
  }

  private void ApplySelectionBoundsVisual(Rect selectionBounds)
  {
    Canvas.SetLeft(SelectionRect, selectionBounds.X);
    Canvas.SetTop(SelectionRect, selectionBounds.Y);
    SelectionRect.Width = selectionBounds.Width;
    SelectionRect.Height = selectionBounds.Height;
    SelectionRect.Visibility = Visibility.Visible;

    Canvas.SetLeft(EditSurface, selectionBounds.X);
    Canvas.SetTop(EditSurface, selectionBounds.Y);
    EditSurface.Width = selectionBounds.Width;
    EditSurface.Height = selectionBounds.Height;
    EditSurface.Visibility = Visibility.Visible;
    SelectedImagePreview.Width = selectionBounds.Width;
    SelectedImagePreview.Height = selectionBounds.Height;

    UpdateDarkOverlay(selectionBounds);
    UpdateSelectionHandles(selectionBounds);
    PositionToolbar(selectionBounds);
  }

  private void UpdateSelectionHandles(Rect selectionBounds)
  {
    if (selectionBounds.IsEmpty || selectionBounds.Width <= 0 || selectionBounds.Height <= 0)
    {
      SelectionHandleCanvas.Visibility = Visibility.Collapsed;
      return;
    }

    var centerX = selectionBounds.Left + selectionBounds.Width / 2.0;
    var centerY = selectionBounds.Top + selectionBounds.Height / 2.0;

    PositionSelectionHandle(HandleTopLeft, selectionBounds.Left, selectionBounds.Top);
    PositionSelectionHandle(HandleTop, centerX, selectionBounds.Top);
    PositionSelectionHandle(HandleTopRight, selectionBounds.Right, selectionBounds.Top);
    PositionSelectionHandle(HandleRight, selectionBounds.Right, centerY);
    PositionSelectionHandle(HandleBottomRight, selectionBounds.Right, selectionBounds.Bottom);
    PositionSelectionHandle(HandleBottom, centerX, selectionBounds.Bottom);
    PositionSelectionHandle(HandleBottomLeft, selectionBounds.Left, selectionBounds.Bottom);
    PositionSelectionHandle(HandleLeft, selectionBounds.Left, centerY);
    SelectionHandleCanvas.Visibility = Visibility.Visible;
  }

  private static void PositionSelectionHandle(FrameworkElement handle, double centerX, double centerY)
  {
    var width = handle.Width > 0 ? handle.Width : 8;
    var height = handle.Height > 0 ? handle.Height : 8;
    Canvas.SetLeft(handle, centerX - width / 2.0);
    Canvas.SetTop(handle, centerY - height / 2.0);
  }

  internal static (WpfPoint Position, bool PlaceAbove) CalculateToolbarPosition(
    Rect selectionBounds,
    WpfSize toolbarSize,
    WpfSize overlaySize)
  {
    const double margin = 8;
    const double gap = 10;
    const double inset = 12;

    var maxX = Math.Max(margin, overlaySize.Width - toolbarSize.Width - margin);
    var maxY = Math.Max(margin, overlaySize.Height - toolbarSize.Height - margin);

    // Align right edge of toolbar with right edge of selection (closest to bottom-right release point).
    var x = Math.Clamp(selectionBounds.Right - toolbarSize.Width, margin, maxX);

    if (selectionBounds.Bottom + gap + toolbarSize.Height <= overlaySize.Height - margin)
    {
      return (new WpfPoint(x, selectionBounds.Bottom + gap), false);
    }

    if (selectionBounds.Top - gap - toolbarSize.Height >= margin)
    {
      return (new WpfPoint(x, selectionBounds.Top - gap - toolbarSize.Height), true);
    }

    // Fullscreen / tall selection fallback: tuck cleanly inside bottom-right of selection.
    var innerX = Math.Clamp(selectionBounds.Right - toolbarSize.Width - inset, margin, maxX);
    var innerY = Math.Clamp(selectionBounds.Bottom - toolbarSize.Height - inset, margin, maxY);
    return (new WpfPoint(innerX, innerY), false);
  }

  private void PositionToolbar(Rect selectionBounds)
  {
    if (ToolbarContainer.Visibility != Visibility.Visible || selectionBounds.IsEmpty)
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
      var clampedX = Math.Clamp(manualPos.X, 8, Math.Max(8, overlaySize.Width - toolbarSize.Width - 8));
      var clampedY = Math.Clamp(manualPos.Y, 8, Math.Max(8, overlaySize.Height - toolbarSize.Height - 8));
      Canvas.SetLeft(ToolbarContainer, clampedX);
      Canvas.SetTop(ToolbarContainer, clampedY);
      return;
    }

    var (position, placeAbove) = CalculateToolbarPosition(selectionBounds, toolbarSize, overlaySize);
    Grid.SetRow(Toolbar, placeAbove ? 1 : 0);
    Grid.SetRow(AnnotationStyleBar, placeAbove ? 0 : 1);
    AnnotationStyleBar.Margin = placeAbove ? new Thickness(0, 0, 0, 6) : new Thickness(0, 6, 0, 0);

    Canvas.SetLeft(ToolbarContainer, position.X);
    Canvas.SetTop(ToolbarContainer, position.Y);
  }

  private async void ShowStatus(string message)
  {
    StatusText.Text = message;
    PositionStatusBadge();
    StatusBadge.Visibility = Visibility.Visible;

    await Task.Delay(1500);

    if (StatusText.Text == message)
    {
      StatusBadge.Visibility = Visibility.Collapsed;
    }
  }

  private void PositionStatusBadge()
  {
    var left = Canvas.GetLeft(ToolbarContainer);
    if (double.IsNaN(left))
    {
      left = 20;
    }

    var top = Canvas.GetTop(ToolbarContainer);
    if (double.IsNaN(top))
    {
      top = 60;
    }

    var badgeTop = top > 48 ? top - 38 : top + ToolbarContainer.ActualHeight + 8;
    Canvas.SetLeft(StatusBadge, Math.Max(10, left));
    Canvas.SetTop(StatusBadge, Math.Clamp(badgeTop, 10, Math.Max(10, Height - 40)));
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
    if (!_isAdjustingSelection && !_selectionBounds.IsEmpty)
    {
      PositionToolbar(_selectionBounds);
    }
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
    var left = imageBounds.Left / scaleX - pad;
    var top = imageBounds.Top / scaleY - pad;
    var width = Math.Max(12, imageBounds.Width / scaleX + pad * 2);
    var height = Math.Max(12, imageBounds.Height / scaleY + pad * 2);

    Canvas.SetLeft(SelectedAnnotationOutline, left);
    Canvas.SetTop(SelectedAnnotationOutline, top);
    SelectedAnnotationOutline.Width = width;
    SelectedAnnotationOutline.Height = height;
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

  private bool TryBeginTextAnnotationReEdit(WpfPoint editSurfacePoint)
  {
    if (_annotationSession is null || _annotationSession.Operations.Count == 0)
    {
      return false;
    }

    var clampedPoint = GetClampedEditSurfacePoint(editSurfacePoint);
    var imagePoint = CreateAnnotationImagePoint(
      clampedPoint,
      _annotationSession.CanvasSize,
      GetSelectedImagePreviewDisplaySize());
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

  private void BeginTextAnnotation(WpfPoint point)
  {
    if (_annotationSession is null)
    {
      return;
    }

    ClearAnnotationPreview();
    _editingTextAnnotationIndex = -1;
    var clampedPoint = GetClampedEditSurfacePoint(point);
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
      var imageLocation = CreateAnnotationImagePoint(
        previewLocation,
        _annotationSession.CanvasSize,
        GetSelectedImagePreviewDisplaySize());
      var fontSize = Math.Max(12, _annotationSession.CurrentSize * 4) * ((GetEditScaleX() + GetEditScaleY()) / 2.0);
      _annotationSession.CommitText(imageLocation, text, _annotationSession.CurrentColor, fontSize);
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
    var previewDisplaySize = GetSelectedImagePreviewDisplaySize();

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
            imagePoints[index] = CreateAnnotationImagePoint(
              _annotationPoints[index],
              _annotationSession.CanvasSize,
              previewDisplaySize);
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
            CreateAnnotationImageBounds(
              previewBounds,
              _annotationSession.CanvasSize,
              previewDisplaySize),
            _annotationSession.CurrentColor,
            GetStrokeThickness(ScreenshotAnnotationTool.Rectangle));
        }
        break;

      case ScreenshotAnnotationTool.Arrow:
        if ((_annotationPoints[0] - endPoint).Length >= 1.5)
        {
          _annotationSession.CommitArrow(
            CreateAnnotationImagePoint(
              _annotationPoints[0],
              _annotationSession.CanvasSize,
              previewDisplaySize),
            CreateAnnotationImagePoint(
              endPoint,
              _annotationSession.CanvasSize,
              previewDisplaySize),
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

    AnnotationStrokePreview.Data = new PathGeometry([figure]);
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

    var arrowSize = _annotationSession?.CurrentSize ?? BrushPreviewThickness;
    AnnotationStrokePreview.Data = BuildFilledArrowPreviewGeometry(startPoint, endPoint, arrowSize);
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

  internal static bool ShouldRenderSelectedImagePreview(ScreenshotAnnotationSession? session)
  {
    return session is not null && session.Operations.Count > 0;
  }

  private void RefreshSelectedImagePreview()
  {
    // When no annotations exist, BackgroundImage underneath the transparent EditSurface
    // already displays the exact pixels — avoid megabyte pixel-copy crops while dragging/resizing.
    if (!ShouldRenderSelectedImagePreview(_annotationSession))
    {
      _selectedImage = null;
      SelectedImagePreview.Source = null;
      return;
    }

    _selectedImage = CropSelection();
    SelectedImagePreview.Source = _selectedImage is null
      ? null
      : GetOutputImage(_selectedImage, _annotationSession);
  }

  private BitmapSource? GetCurrentOutputImage()
  {
    var cropped = CropSelection();
    if (cropped == null)
    {
      return null;
    }

    _selectedImage = cropped;
    return GetOutputImage(cropped, _annotationSession);
  }

  private void DiscardAnnotations()
  {
    if (_annotationSession is null)
    {
      return;
    }

    ApplyEditModeState(DiscardAnnotationsForLongScreenshot(CaptureEditModeState()));
    ClearSelectedAnnotation();
    _annotationPoints.Clear();
    ClearAnnotationPreview();
  }

  private void ResetSelection()
  {
    _isSelecting = false;
    _hasDraggedSelection = false;
    _hoveredWindowRectPx = null;
    HideCursorLoupe();
    _isDraggingToolbar = false;
    _manualToolbarPosition = null;
    _manualOcrPanelPosition = null;
    _editingTextAnnotationIndex = -1;
    CloseOcrPanel();
    ResetSelectionAdjustmentState();
    ResetAnnotationDragState();
    ClearSelectedAnnotation();
    _annotationPoints.Clear();
    ApplyEditModeState(ResetEditModeState(CaptureEditModeState()));
    _selectedImage = null;

    ReleaseMouseCapture();
    SelectionRect.Visibility = Visibility.Collapsed;
    SelectionHandleCanvas.Visibility = Visibility.Collapsed;
    SelectedAnnotationOutline.Visibility = Visibility.Collapsed;
    EditSurface.Visibility = Visibility.Collapsed;
    ToolbarContainer.Visibility = Visibility.Collapsed;
    AnnotationStyleBar.Visibility = Visibility.Collapsed;
    StatusBadge.Visibility = Visibility.Collapsed;
    PositionOverlayHintOnCursorMonitor();
    OverlayHint.Visibility = Visibility.Visible;
    SizeIndicator.Visibility = Visibility.Collapsed;
    SelectedImagePreview.Source = null;
    ClearAnnotationPreview();
    UpdateDarkOverlay(null);
    Cursor = WpfCursors.Cross;
  }

  private EditModeState CaptureEditModeState()
  {
    return new EditModeState(_isEditMode, _isAnnotating, _selectedRegion, _selectionBounds, _annotationSession);
  }

  private void ApplyEditModeState(EditModeState state)
  {
    _isEditMode = state.IsEditMode;
    _isAnnotating = state.IsAnnotating;
    _selectedRegion = state.SelectedRegion;
    _selectionBounds = state.SelectionBounds;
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

  private void BeginSelectionAdjustment(SelectionAdjustmentKind kind, WpfPoint point)
  {
    if (AnnotationTextBox.Visibility == Visibility.Visible)
    {
      CommitTextAnnotation();
    }

    ClearAnnotationPreview();
    ResetAnnotationDragState();
    _annotationPoints.Clear();
    _manualToolbarPosition = null;
    _isAdjustingSelection = true;
    _selectionAdjustmentKind = kind;
    _selectionAdjustmentStartPoint = point;
    _selectionAdjustmentStartBounds = _selectionBounds;
    Cursor = GetCursorForSelectionAdjustment(kind);
    SizeIndicator.Visibility = Visibility.Visible;
    if (kind != SelectionAdjustmentKind.Move)
    {
      ToolbarContainer.Opacity = 0;
      ToolbarContainer.IsHitTestVisible = false;
    }

    CaptureMouse();
  }

  private void UpdateSelectionAdjustment(WpfPoint point)
  {
    if (!_isAdjustingSelection)
    {
      return;
    }

    var delta = point - _selectionAdjustmentStartPoint;
    var adjustedBounds = ApplySelectionAdjustment(
      _selectionAdjustmentKind,
      _selectionAdjustmentStartBounds,
      delta,
      new WpfSize(Width, Height),
      MinimumSelectionSizeDip);

    if (ShouldRefreshSelectionPreviewAfterBoundsChange(_selectionBounds, adjustedBounds))
    {
      var selectedRegion = CreatePixelSelectionRegion(adjustedBounds);
      if (_selectionAdjustmentKind == SelectionAdjustmentKind.Move)
      {
        selectedRegion = CreateMovedPixelSelectionRegion(_selectedRegion, selectedRegion, _metrics.VirtualScreenPx);
      }

      ApplyEditModeState(AdjustEditModeSelection(CaptureEditModeState(), selectedRegion, adjustedBounds, _selectionAdjustmentKind));
      ApplySelectionBoundsVisual(adjustedBounds);
      RefreshSelectedImagePreview();
    }

    UpdateSizeIndicator(adjustedBounds);
  }

  private void EndSelectionAdjustment(WpfPoint point)
  {
    UpdateSelectionAdjustment(point);
    ResetSelectionAdjustmentState();
    ReleaseMouseCapture();
    SizeIndicator.Visibility = Visibility.Collapsed;
    ToolbarContainer.Opacity = 1;
    ToolbarContainer.IsHitTestVisible = true;
    UpdateAnnotationToolbarState();
    UpdateSelectionAdjustmentCursor(point);
  }

  private void ResetSelectionAdjustmentState()
  {
    _isAdjustingSelection = false;
    _selectionAdjustmentKind = SelectionAdjustmentKind.None;
    _selectionAdjustmentStartPoint = default;
    _selectionAdjustmentStartBounds = Rect.Empty;
  }

  private void UpdateSelectionAdjustmentCursor(WpfPoint point)
  {
    if (!_isEditMode || _isAnnotating || _isDraggingAnnotation || _isAdjustingSelection || _isSelecting || _isDraggingToolbar || _isDraggingOcrPanel)
    {
      return;
    }

    var resizeKind = HitTestSelectionAdjustment(
      _selectionBounds,
      point,
      SelectionResizeHandleSizeDip,
      SelectionMoveBorderToleranceDip,
      moveSelection: false);
    if (resizeKind != SelectionAdjustmentKind.None)
    {
      Cursor = GetCursorForSelectionAdjustment(resizeKind);
      return;
    }

    if (IsSelectionMoveRequested() && _selectionBounds.Contains(point))
    {
      Cursor = WpfCursors.SizeAll;
      return;
    }

    Cursor = GetCursorForActiveAnnotationTool();
  }

  private bool IsSelectionMoveRequested()
  {
    return _annotationSession?.ActiveTool == ScreenshotAnnotationTool.None || Keyboard.IsKeyDown(Key.Space);
  }

  private void UpdateSizeIndicator(Rect selectionBounds)
  {
    SizeText.Text = $"{_selectedRegion.Width} x {_selectedRegion.Height}";
    SizeIndicator.Visibility = Visibility.Visible;
    Canvas.SetLeft(SizeIndicator, selectionBounds.Left);
    Canvas.SetTop(SizeIndicator, selectionBounds.Top > 30 ? selectionBounds.Top - 28 : selectionBounds.Top + 8);
  }

  private static WpfCursor GetCursorForSelectionAdjustment(SelectionAdjustmentKind kind)
  {
    return kind switch
    {
      SelectionAdjustmentKind.Move => WpfCursors.SizeAll,
      SelectionAdjustmentKind.ResizeLeft or SelectionAdjustmentKind.ResizeRight => WpfCursors.SizeWE,
      SelectionAdjustmentKind.ResizeTop or SelectionAdjustmentKind.ResizeBottom => WpfCursors.SizeNS,
      SelectionAdjustmentKind.ResizeTopLeft or SelectionAdjustmentKind.ResizeBottomRight => WpfCursors.SizeNWSE,
      SelectionAdjustmentKind.ResizeTopRight or SelectionAdjustmentKind.ResizeBottomLeft => WpfCursors.SizeNESW,
      _ => WpfCursors.Arrow,
    };
  }

  private bool TryBeginAnnotationDrag(WpfPoint editSurfacePoint)
  {
    if (_annotationSession is null || _annotationSession.Operations.Count == 0)
    {
      return false;
    }

    var clampedPoint = GetClampedEditSurfacePoint(editSurfacePoint);
    var imagePoint = CreateAnnotationImagePoint(
      clampedPoint,
      _annotationSession.CanvasSize,
      GetSelectedImagePreviewDisplaySize());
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

  private void UpdateAnnotationDrag(WpfPoint editSurfacePoint)
  {
    if (_annotationSession is null || _draggedAnnotationIndex < 0)
    {
      return;
    }

    var clampedPoint = GetClampedEditSurfacePoint(editSurfacePoint);
    var imagePoint = CreateAnnotationImagePoint(
      clampedPoint,
      _annotationSession.CanvasSize,
      GetSelectedImagePreviewDisplaySize());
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
    var previewDisplaySize = GetSelectedImagePreviewDisplaySize();
    var editX = point.X;
    var editY = point.Y;

    return new WpfPoint(
      Math.Clamp(editX, 0, Math.Max(0, previewDisplaySize.Width)),
      Math.Clamp(editY, 0, Math.Max(0, previewDisplaySize.Height)));
  }

  private double GetEditScaleX()
  {
    var previewDisplaySize = GetSelectedImagePreviewDisplaySize();
    return previewDisplaySize.Width <= 0 ? 1 : _annotationSession?.CanvasSize.Width / previewDisplaySize.Width ?? 1;
  }

  private double GetEditScaleY()
  {
    var previewDisplaySize = GetSelectedImagePreviewDisplaySize();
    return previewDisplaySize.Height <= 0 ? 1 : _annotationSession?.CanvasSize.Height / previewDisplaySize.Height ?? 1;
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

  private static PathGeometry BuildFilledArrowPreviewGeometry(
    WpfPoint startPoint,
    WpfPoint endPoint,
    double strokeThickness)
  {
    var dx = endPoint.X - startPoint.X;
    var dy = endPoint.Y - startPoint.Y;
    var length = Math.Sqrt(dx * dx + dy * dy);
    if (length < 1)
    {
      return Geometry.Empty.GetFlattenedPathGeometry();
    }

    var unitX = dx / length;
    var unitY = dy / length;
    var headLength = Math.Min(length * 0.45, Math.Clamp(strokeThickness * 8.0, 18.0, 48.0));
    var headHalfWidth = Math.Min(length * 0.28, Math.Clamp(strokeThickness * 5.0, 12.0, 30.0));
    var shaftHalfWidth = headHalfWidth * 0.45;
    var baseX = endPoint.X - unitX * headLength;
    var baseY = endPoint.Y - unitY * headLength;
    var normalX = -unitY;
    var normalY = unitX;

    var figure = new PathFigure
    {
      StartPoint = new WpfPoint(startPoint.X + normalX * shaftHalfWidth, startPoint.Y + normalY * shaftHalfWidth),
      IsClosed = true,
      IsFilled = true
    };

    figure.Segments.Add(new LineSegment(new WpfPoint(baseX + normalX * shaftHalfWidth, baseY + normalY * shaftHalfWidth), true));
    figure.Segments.Add(new LineSegment(new WpfPoint(baseX + normalX * headHalfWidth, baseY + normalY * headHalfWidth), true));
    figure.Segments.Add(new LineSegment(endPoint, true));
    figure.Segments.Add(new LineSegment(new WpfPoint(baseX - normalX * headHalfWidth, baseY - normalY * headHalfWidth), true));
    figure.Segments.Add(new LineSegment(new WpfPoint(baseX - normalX * shaftHalfWidth, baseY - normalY * shaftHalfWidth), true));
    figure.Segments.Add(new LineSegment(new WpfPoint(startPoint.X - normalX * shaftHalfWidth, startPoint.Y - normalY * shaftHalfWidth), true));

    return new PathGeometry([figure]);
  }

  private static Rect CreateNormalizedRect(WpfPoint startPoint, WpfPoint endPoint)
  {
    return new Rect(
      Math.Min(startPoint.X, endPoint.X),
      Math.Min(startPoint.Y, endPoint.Y),
      Math.Abs(endPoint.X - startPoint.X),
      Math.Abs(endPoint.Y - startPoint.Y));
  }

  private static bool IsWithinHandle(WpfPoint point, WpfPoint handleCenter, double halfHandleSize)
  {
    return Math.Abs(point.X - handleCenter.X) <= halfHandleSize &&
           Math.Abs(point.Y - handleCenter.Y) <= halfHandleSize;
  }

  private static bool AdjustsLeft(SelectionAdjustmentKind kind)
  {
    return kind is SelectionAdjustmentKind.ResizeLeft
      or SelectionAdjustmentKind.ResizeTopLeft
      or SelectionAdjustmentKind.ResizeBottomLeft;
  }

  private static bool AdjustsRight(SelectionAdjustmentKind kind)
  {
    return kind is SelectionAdjustmentKind.ResizeRight
      or SelectionAdjustmentKind.ResizeTopRight
      or SelectionAdjustmentKind.ResizeBottomRight;
  }

  private static bool AdjustsTop(SelectionAdjustmentKind kind)
  {
    return kind is SelectionAdjustmentKind.ResizeTop
      or SelectionAdjustmentKind.ResizeTopLeft
      or SelectionAdjustmentKind.ResizeTopRight;
  }

  private static bool AdjustsBottom(SelectionAdjustmentKind kind)
  {
    return kind is SelectionAdjustmentKind.ResizeBottom
      or SelectionAdjustmentKind.ResizeBottomLeft
      or SelectionAdjustmentKind.ResizeBottomRight;
  }

  private static WpfPoint ToImagePoint(WpfPoint editPoint, double scaleX, double scaleY)
  {
    return new WpfPoint(editPoint.X * scaleX, editPoint.Y * scaleY);
  }

  internal static WpfPoint CreateAnnotationImagePoint(
    WpfPoint editPoint,
    WpfSize canvasSizePx,
    WpfSize previewDisplaySizeDip)
  {
    var safePreviewWidth = previewDisplaySizeDip.Width <= 0 ? 1.0 : previewDisplaySizeDip.Width;
    var safePreviewHeight = previewDisplaySizeDip.Height <= 0 ? 1.0 : previewDisplaySizeDip.Height;
    var scaleX = canvasSizePx.Width / safePreviewWidth;
    var scaleY = canvasSizePx.Height / safePreviewHeight;
    return ToImagePoint(editPoint, scaleX, scaleY);
  }

  internal static Rect CreateAnnotationImageBounds(
    Rect previewBoundsDip,
    WpfSize canvasSizePx,
    WpfSize previewDisplaySizeDip)
  {
    var topLeft = CreateAnnotationImagePoint(
      new WpfPoint(previewBoundsDip.Left, previewBoundsDip.Top),
      canvasSizePx,
      previewDisplaySizeDip);
    var bottomRight = CreateAnnotationImagePoint(
      new WpfPoint(previewBoundsDip.Right, previewBoundsDip.Bottom),
      canvasSizePx,
      previewDisplaySizeDip);

    return new Rect(
      topLeft.X,
      topLeft.Y,
      Math.Max(0, bottomRight.X - topLeft.X),
      Math.Max(0, bottomRight.Y - topLeft.Y));
  }

  private Rect GetDisplayedElementBounds(FrameworkElement element)
  {
    var actualWidth = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
    var actualHeight = element.ActualHeight > 0 ? element.ActualHeight : element.Height;
    if (actualWidth <= 0 || actualHeight <= 0)
    {
      return Rect.Empty;
    }

    var origin = element.TranslatePoint(new WpfPoint(0, 0), this);
    return new Rect(origin.X, origin.Y, actualWidth, actualHeight);
  }

  private WpfSize GetSelectedImagePreviewDisplaySize()
  {
    var actualWidth = SelectedImagePreview.ActualWidth > 0 ? SelectedImagePreview.ActualWidth : EditSurface.ActualWidth;
    var actualHeight = SelectedImagePreview.ActualHeight > 0 ? SelectedImagePreview.ActualHeight : EditSurface.ActualHeight;
    var width = actualWidth > 0 ? actualWidth : Math.Max(0, EditSurface.Width);
    var height = actualHeight > 0 ? actualHeight : Math.Max(0, EditSurface.Height);
    return new WpfSize(width, height);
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
      // Clipboard may be locked.
    }
  }

  private string? SaveToFile(BitmapSource image)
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
          : _settings.ScreenshotSavePath,
      };

      if (dialog.ShowDialog() != true)
      {
        return null;
      }

      var ext = System.IO.Path.GetExtension(dialog.FileName).ToLowerInvariant();
      BitmapEncoder encoder = ext switch
      {
        ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
        ".bmp" => new BmpBitmapEncoder(),
        _ => new PngBitmapEncoder(),
      };

      encoder.Frames.Add(BitmapFrame.Create(image));
      using var fileStream = new FileStream(dialog.FileName, FileMode.Create);
      encoder.Save(fileStream);
      return dialog.FileName;
    }
    catch
    {
      // Save failed.
      return null;
    }
  }
}
