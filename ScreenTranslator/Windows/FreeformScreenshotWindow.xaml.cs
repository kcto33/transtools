using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
  private const double MosaicPreviewThickness = 12;

  private readonly AppSettings _settings;
  private readonly Action<BitmapSource, WinRect, double, double> _onPinRequested;

  private readonly List<WpfPoint> _pathPoints = new();
  private readonly List<WpfPoint> _annotationPoints = new();
  private bool _isDrawing;
  private bool _isEditMode;
  private bool _isAnnotating;
  private bool _isDraggingAnnotation;
  private int _draggedAnnotationIndex = -1;
  private int _selectedAnnotationIndex = -1;
  private WpfPoint _lastAnnotationDragImagePoint;
  private bool _isSyncingAnnotationToolbar;
  private BitmapSource? _capturedScreen;
  private BitmapSource? _selectedImage;
  private ScreenshotAnnotationSession? _annotationSession;
  private WinRect _virtualScreenPx;
  private double _dpiScaleX = 1.0;
  private double _dpiScaleY = 1.0;
  private PathGeometry? _completedGeometry;
  private Rect _boundingRect;

  public FreeformScreenshotWindow(
    AppSettings settings,
    Action<BitmapSource, WinRect, double, double> onPinRequested)
  {
    _settings = settings;
    _onPinRequested = onPinRequested;
    InitializeComponent();

    Loaded += OnLoaded;
    MouseLeftButtonDown += OnMouseLeftButtonDown;
    MouseMove += OnMouseMove;
    MouseLeftButtonUp += OnMouseLeftButtonUp;
    KeyDown += OnKeyDown;
  }

  private void OnLoaded(object sender, RoutedEventArgs e)
  {
    RefreshDpiScale();
    _virtualScreenPx = ScreenMetricsService.GetVirtualScreenBoundsPx();
    CaptureAllScreens(_virtualScreenPx);

    Left = _virtualScreenPx.Left / _dpiScaleX;
    Top = _virtualScreenPx.Top / _dpiScaleY;
    Width = Math.Max(1, _virtualScreenPx.Width / _dpiScaleX);
    Height = Math.Max(1, _virtualScreenPx.Height / _dpiScaleY);
    ScreenMetricsService.PositionWindowAtPixelBounds(this, _virtualScreenPx);

    UpdateDarkOverlay(null);

    Focus();
    Cursor = WpfCursors.Pen;
  }

  private void CaptureAllScreens(WinRect virtualScreenPx)
  {
    var left = virtualScreenPx.Left;
    var top = virtualScreenPx.Top;
    var width = virtualScreenPx.Width;
    var height = virtualScreenPx.Height;

    using var bitmap = new System.Drawing.Bitmap(width, height);
    using var graphics = System.Drawing.Graphics.FromImage(bitmap);
    graphics.CopyFromScreen(left, top, 0, 0, new System.Drawing.Size(width, height));

    _capturedScreen = ConvertToBitmapSource(bitmap);
    BackgroundImage.Source = _capturedScreen;
    BackgroundImage.Width = Math.Max(1, width / _dpiScaleX);
    BackgroundImage.Height = Math.Max(1, height / _dpiScaleY);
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
    if (Toolbar.Visibility == Visibility.Visible && IsDescendant(Toolbar, e.OriginalSource as DependencyObject))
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

      var isWithinEditSurface = IsDescendant(EditSurface, originalSource);
      if (_annotationSession is null ||
          _annotationSession.ActiveTool == ScreenshotAnnotationTool.None ||
          !isWithinEditSurface ||
          !IsWithinEditableMask(e.GetPosition(this)))
      {
        ClearSelectedAnnotation();
        return;
      }

      if (ShouldCommitTextDraftBeforeStartingNewTextAnnotation(
            isTextBoxVisible,
            _annotationSession.ActiveTool,
            isTextBoxClick))
      {
        CommitTextAnnotation();
      }

      if (TryBeginAnnotationDrag(e.GetPosition(this)))
      {
        return;
      }

      ClearSelectedAnnotation();

      if (_annotationSession.ActiveTool == ScreenshotAnnotationTool.Text)
      {
        BeginTextAnnotation(e.GetPosition(this));
        return;
      }

      BeginAnnotation(e.GetPosition(this));
      return;
    }

    _isDrawing = true;
    _pathPoints.Clear();

    var point = e.GetPosition(this);
    _pathPoints.Add(point);

    HintBorder.Visibility = Visibility.Collapsed;
    CaptureMouse();

    UpdateFreeformPath();
  }

  private void OnMouseMove(object sender, WpfMouseEventArgs e)
  {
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

  private void OnKeyDown(object sender, WpfKeyEventArgs e)
  {
    if (e.Key == Key.Escape)
    {
      Close();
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
    var fullRect = new RectangleGeometry(new Rect(0, 0, Width, Height));

    if (selection != null)
    {
      DarkOverlay.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, selection);
    }
    else
    {
      DarkOverlay.Data = fullRect;
    }
  }

  private void ShowToolbar()
  {
    Toolbar.Visibility = Visibility.Visible;

    var toolbarY = _boundingRect.Bottom + 10;
    if (toolbarY + 40 > Height)
    {
      toolbarY = _boundingRect.Top - 50;
    }

    Canvas.SetLeft(Toolbar, Math.Max(10, _boundingRect.Left));
    Canvas.SetTop(Toolbar, toolbarY);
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
    annotationSession.SetActiveTool(ScreenshotAnnotationTool.Brush);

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

  private void BtnCopy_Click(object sender, RoutedEventArgs e)
  {
    CopySelection();
    Close();
  }

  private void BtnSave_Click(object sender, RoutedEventArgs e)
  {
    SaveSelection();
    Close();
  }

  private void BtnBrush_Click(object sender, RoutedEventArgs e)
  {
    SetActiveAnnotationTool(ScreenshotAnnotationTool.Brush);
  }

  private void BtnText_Click(object sender, RoutedEventArgs e)
  {
    SetActiveAnnotationTool(ScreenshotAnnotationTool.Text);
  }

  private void BtnRectangle_Click(object sender, RoutedEventArgs e)
  {
    SetActiveAnnotationTool(ScreenshotAnnotationTool.Rectangle);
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

    if (HasSelectedAnnotation())
    {
      _annotationSession.SetAnnotationColor(_selectedAnnotationIndex, color);
      RefreshSelectedImagePreview();
      UpdateAnnotationToolbarState();
      return;
    }

    _annotationSession.SetAnnotationColor(color);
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
      RefreshSelectedImagePreview();
      UpdateAnnotationToolbarState();
      return;
    }

    _annotationSession.SetAnnotationSize(e.NewValue);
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
    SetActiveAnnotationTool(ScreenshotAnnotationTool.Arrow);
  }

  private void BtnMosaic_Click(object sender, RoutedEventArgs e)
  {
    SetActiveAnnotationTool(ScreenshotAnnotationTool.Mosaic);
  }

  private void UndoAnnotation_CanExecute(object sender, CanExecuteRoutedEventArgs e)
  {
    e.CanExecute = _isEditMode && !_isAnnotating && !_isDraggingAnnotation &&
                   !IsDescendant(AnnotationTextBox, e.OriginalSource as DependencyObject) && _annotationSession?.Operations.Count > 0;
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
    ResetAnnotationDragState();
    ClearSelectedAnnotation();
    _selectedImage = null;
    ApplyEditModeState(ResetEditModeState());
    _completedGeometry = null;
    _boundingRect = Rect.Empty;

    ReleaseMouseCapture();
    FreeformPath.Data = null;
    EditSurface.Visibility = Visibility.Collapsed;
    EditSurface.Clip = null;
    SelectedImagePreview.Source = null;
    ClearAnnotationPreview();
    UpdateDarkOverlay(null);
    Toolbar.Visibility = Visibility.Collapsed;
    HintBorder.Visibility = Visibility.Visible;

    Cursor = WpfCursors.Pen;
  }

  private void PinSelection()
  {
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
      SaveToFile(output);
    }

    var dpiScale = GetCurrentSelectionDpiScale();
    var physicalBounds = GetPhysicalBoundingRect();
    _onPinRequested(output, physicalBounds, dpiScale.DpiScaleX, dpiScale.DpiScaleY);
    Close();
  }

  private void CopySelection()
  {
    var output = GetCurrentOutputImage();
    if (output == null)
    {
      return;
    }

    CopyToClipboard(output);

    if (_settings.ScreenshotAutoSave)
    {
      SaveToFile(output);
    }
  }

  private void SaveSelection()
  {
    var output = GetCurrentOutputImage();
    if (output == null)
    {
      return;
    }

    if (_settings.ScreenshotAutoCopy)
    {
      CopyToClipboard(output);
    }

    SaveToFile(output);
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
    SetActiveAnnotationTool(ScreenshotAnnotationTool.Brush);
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

  private void UpdateAnnotationToolbarState()
  {
    if (_annotationSession is null)
    {
      return;
    }

    var selectedBackground = new SolidColorBrush(WpfColor.FromArgb(102, 0, 183, 255));
    var transparentBackground = WpfBrushes.Transparent;

    BtnBrush.Background = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Brush ? selectedBackground : transparentBackground;
    BtnText.Background = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Text ? selectedBackground : transparentBackground;
    BtnRectangle.Background = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Rectangle ? selectedBackground : transparentBackground;
    BtnArrow.Background = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Arrow ? selectedBackground : transparentBackground;
    BtnMosaic.Background = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic ? selectedBackground : transparentBackground;
    BtnUndo.IsEnabled = _annotationSession.Operations.Count > 0;
    BtnClear.IsEnabled = _annotationSession.Operations.Count > 0;

    var toolbarColor = _annotationSession.CurrentColor;
    var toolbarSize = _annotationSession.CurrentSize;
    if (HasSelectedAnnotation())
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
    }
    finally
    {
      _isSyncingAnnotationToolbar = false;
    }

    UpdateColorPaletteState(toolbarColor);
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
      button.BorderBrush = isSelected ? WpfBrushes.White : new SolidColorBrush(WpfColor.FromArgb(102, 255, 255, 255));
      button.BorderThickness = isSelected ? new Thickness(2) : new Thickness(1);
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

  private void BeginTextAnnotation(WpfPoint windowPoint)
  {
    if (_annotationSession is null)
    {
      return;
    }

    ClearAnnotationPreview();
    var clampedPoint = GetClampedEditSurfacePoint(windowPoint);
    AnnotationTextBox.Text = string.Empty;
    AnnotationTextBox.Foreground = new SolidColorBrush(_annotationSession.CurrentColor);
    AnnotationTextBox.FontSize = _annotationSession.CurrentSize * 4;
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

    var previewLocation = new WpfPoint(
      Canvas.GetLeft(AnnotationTextBox),
      Canvas.GetTop(AnnotationTextBox));
    var scaleX = GetEditScaleX();
    var scaleY = GetEditScaleY();
    var fontSize = (_annotationSession.CurrentSize * 4) * ((scaleX + scaleY) / 2.0);

    _annotationSession.CommitText(
      ToImagePoint(previewLocation, scaleX, scaleY),
      AnnotationTextBox.Text,
      _annotationSession.CurrentColor,
      fontSize);

    CancelTextAnnotation();
    RefreshSelectedImagePreview();
    UpdateAnnotationToolbarState();
  }

  private void CancelTextAnnotation()
  {
    AnnotationTextBox.Visibility = Visibility.Collapsed;
    AnnotationTextBox.Text = string.Empty;
  }

  private void AnnotationTextBox_KeyDown(object sender, WpfKeyEventArgs e)
  {
    if (ShouldCommitTextAnnotationKey(e.Key, Keyboard.Modifiers))
    {
      CommitTextAnnotation();
      e.Handled = true;
      return;
    }

    if (e.Key == Key.Escape)
    {
      CancelTextAnnotation();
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
      ? new SolidColorBrush(WpfColor.FromRgb(255, 170, 0))
      : new SolidColorBrush(_annotationSession.CurrentColor);
    AnnotationStrokePreview.StrokeThickness = _annotationSession.ActiveTool == ScreenshotAnnotationTool.Mosaic
      ? MosaicPreviewThickness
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

    return _annotationSession.Operations[operationIndex] is TextAnnotationOperation
      ? storedSize / (scale * 4.0)
      : storedSize / scale;
  }

  private double GetSelectedAnnotationStoredSize(double sliderSize)
  {
    var scale = (GetEditScaleX() + GetEditScaleY()) / 2.0;
    if (scale <= 0)
    {
      scale = 1.0;
    }

    return _annotationSession?.Operations[_selectedAnnotationIndex] is TextAnnotationOperation
      ? sliderSize * 4.0 * scale
      : sliderSize * scale;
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
    return tool switch
    {
      ScreenshotAnnotationTool.Mosaic => MosaicPreviewThickness * scale,
      _ => (_annotationSession?.CurrentSize ?? BrushPreviewThickness) * scale,
    };
  }

  private void RefreshDpiScale()
  {
    var dpi = ScreenMetricsService.GetDpiScale(this, _dpiScaleX, _dpiScaleY);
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

      child = VisualTreeHelper.GetParent(child);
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

  private void SaveToFile(BitmapSource image)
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
        return;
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
    }
    catch
    {
      // Save failed, ignore
    }
  }
}
