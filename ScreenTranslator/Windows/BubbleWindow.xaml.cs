using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Screen = System.Windows.Forms.Screen;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfBrush = System.Windows.Media.Brush;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using DpiScale = System.Windows.DpiScale;
using CornerRadius = System.Windows.CornerRadius;
using Thickness = System.Windows.Thickness;

namespace ScreenTranslator.Windows;

public partial class BubbleWindow : Window
{
  private const double StripExpandedHeight = 30;
  private const long MouseHookGracePeriodMs = 180;
  private static readonly IntPtr HwndTopmost = new(-1);
  private const string SpeakTooltipKey = "Bubble_SpeakTooltip";
  private const string StopSpeakingTooltipKey = "Bubble_StopSpeakTooltip";

  private static readonly WpfColor StripObsidianColor = WpfColor.FromRgb(0x14, 0x14, 0x16);
  private static readonly WpfColor StripHoverColor = WpfColor.FromRgb(0x1E, 0x22, 0x2B);
  private static readonly WpfColor StripCopiedColor = WpfColor.FromRgb(0x15, 0x80, 0x3D);
  private static readonly WpfColor StripBothColor = WpfColor.FromRgb(0x10, 0x21, 0x17);
  private static readonly WpfColor StripInfoColor = WpfColor.FromRgb(0x1F, 0x24, 0x2D);
  private static readonly WpfColor CopyGlowBorderColor = WpfColor.FromRgb(0x22, 0xC5, 0x5E);
  private static readonly WpfBrush SpeakIdleBgBrush = CreateFrozenBrush(0x1A, 0x80, 0x80, 0x80);
  private static readonly WpfBrush SpeakActiveBgBrush = CreateFrozenBrush(0xFF, 0x18, 0x18, 0x1B);
  private static readonly WpfBrush PinActiveBrush = CreateFrozenBrush(0xFF, 0x60, 0xA5, 0xFA);
  private static readonly WpfBrush PinIdleBrush = CreateFrozenBrush(0xFF, 0xE5, 0xE7, 0xEB);

  private static WpfBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
  {
    var brush = new SolidColorBrush(WpfColor.FromArgb(a, r, g, b));
    brush.Freeze();
    return brush;
  }

  private readonly Screen _screen;
  private readonly BubbleSettings _bubbleSettings;
  private readonly Func<string, string, CancellationToken, Task<string>>? _retranslateAsync;
  private DpiScale _dpi;
  private readonly DispatcherTimer _autoClose;
  private readonly DispatcherTimer _hoverLeaveTimer;
  private readonly DispatcherTimer _copyResetTimer;
  private readonly DispatcherTimer _infoResetTimer;
  private readonly SpeechService _speech;
  private WpfColor _baseBorderColor = WpfColor.FromArgb(0x22, 0x00, 0x00, 0x00);
  private string _translationDisplay = string.Empty;
  private string _translationCopyText = string.Empty;
  private string _originalCopyText = string.Empty;
  private string? _sourceLanguage;
  private string _currentTargetLanguage = "zh-Hans";
  private bool _showingOriginal;
  private bool _isLoading;
  private bool _isSpeaking;
  private bool _isCopied;
  private bool _isHovered;
  private bool _isPinned;
  private bool _stripOpen;
  private string? _transientInfoText;
  private string _transientInfoGlyph = "\uE946";
  private bool _hasPlaced;
  private bool _isRepositioning;
  private bool _dragPending;
  private bool _isDragging;
  private bool _userDragged;
  private NativeMethods.POINT _dragStartCursor;
  private System.Drawing.Point _dragStartWindowPos;
  private Rectangle _selectionPx;
  private IntPtr _hwnd;
  private IntPtr _mouseHook;
  private NativeMethods.LowLevelMouseProc? _mouseHookProc;
  private long _mouseHookArmedAtTick;
  private CancellationTokenSource? _retranslateCts;
  private bool _eqRunning;
  private bool _shimmerRunning;

  public BubbleWindow(
    Screen screen,
    BubbleSettings? bubbleSettings = null,
    Func<string, string, CancellationToken, Task<string>>? retranslateAsync = null)
  {
    InitializeComponent();
    _screen = screen;
    _bubbleSettings = bubbleSettings ?? new BubbleSettings();
    _retranslateAsync = retranslateAsync;

    ApplyBubbleStyle();

    _speech = new SpeechService();
    _speech.SpeakCompleted += OnSpeechCompleted;

    _autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
    _autoClose.Tick += (_, _) =>
    {
      if (!_isPinned && !_isHovered && !_isSpeaking && !_isLoading && !_isDragging)
        Close();
    };

    _hoverLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
    _hoverLeaveTimer.Tick += (_, _) =>
    {
      _hoverLeaveTimer.Stop();
      if (!IsMouseOver)
      {
        _isHovered = false;
        UpdateDynamicStrip();
        TryRestartAutoClose();
      }
    };

    _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
    _copyResetTimer.Tick += (_, _) =>
    {
      _copyResetTimer.Stop();
      _isCopied = false;
      UpdateDynamicStrip();
    };

    _infoResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
    _infoResetTimer.Tick += (_, _) =>
    {
      _infoResetTimer.Stop();
      _transientInfoText = null;
      UpdateDynamicStrip();
    };

    MouseRightButtonDown += OnBubbleRightClick;
    PreviewMouseDown += OnBubblePreviewMouseDown;
    PreviewMouseLeftButtonDown += OnBubblePreviewLeftButtonDown;
    PreviewMouseMove += OnBubblePreviewMouseMove;
    PreviewMouseLeftButtonUp += OnBubblePreviewLeftButtonUp;
    LostMouseCapture += OnBubbleLostMouseCapture;
    MouseEnter += OnBubbleMouseEnter;
    MouseLeave += OnBubbleMouseLeave;
    SizeChanged += OnBubbleSizeChanged;

    SetSpeakingUi(false);
    UpdatePinUi();
  }

  internal static string GetAlternateTargetLanguage(string? currentTarget)
  {
    if (!string.IsNullOrWhiteSpace(currentTarget) &&
        currentTarget.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase))
    {
      return "en";
    }

    return "zh-Hans";
  }

  internal static string GetShortLanguageBadge(string langCode)
  {
    return langCode.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "中" : "EN";
  }

  private static string GetLanguageDisplayName(string langCode)
  {
    var isChineseUi = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    if (langCode.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase))
      return isChineseUi ? "中文" : "Chinese";

    return isChineseUi ? "英文" : "English";
  }

  private void ApplyBubbleStyle()
  {
    try
    {
      Chrome.Background = BubbleSkinService.CreateBackground(_bubbleSettings);

      _baseBorderColor = (WpfColor)WpfColorConverter.ConvertFromString(_bubbleSettings.BorderColor);
      Chrome.BorderBrush = new SolidColorBrush(_baseBorderColor);

      var radius = Math.Max(0, _bubbleSettings.CornerRadius);
      Chrome.CornerRadius = new CornerRadius(radius);
      var innerRadius = Math.Max(0, radius - 1);
      DynamicStrip.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);

      var pad = Math.Max(4, _bubbleSettings.Padding);
      ContentBorder.Padding = new Thickness(pad, Math.Max(6, pad - 2), pad, Math.Max(6, pad - 2));

      var textColor = (WpfColor)WpfColorConverter.ConvertFromString(_bubbleSettings.TextColor);
      var textBrush = new SolidColorBrush(textColor);
      TranslationText.Foreground = textBrush;

      var waveBrush = new SolidColorBrush(WpfColor.FromArgb(0xB8, textColor.R, textColor.G, textColor.B));
      IdleWave1.Background = waveBrush;
      IdleWave2.Background = waveBrush;
      IdleWave3.Background = waveBrush;

      var resolvedFont = BubbleSkinService.CreateFontFamily(_bubbleSettings.FontFamily);
      Chrome.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, resolvedFont);
      TranslationText.FontFamily = resolvedFont;
      TranslationText.FontSize = _bubbleSettings.FontSize;
      TranslationText.LineHeight = Math.Ceiling(_bubbleSettings.FontSize * 1.42);
      TranslationText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
    }
    catch
    {
      // Keep safe defaults if any custom style value is invalid.
    }
  }

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);
    _dpi = VisualTreeHelper.GetDpi(this);

    _hwnd = new WindowInteropHelper(this).Handle;
    var ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
    ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
    NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, ex);

    EnsureMouseHook();
  }

  public void ShowPlaceholder(Rectangle selectionPx, string? loadingStatus = null)
  {
    _selectionPx = selectionPx;
    _userDragged = false;
    _translationDisplay = "…";
    _translationCopyText = string.Empty;
    _originalCopyText = string.Empty;
    _sourceLanguage = null;
    _showingOriginal = false;
    _isLoading = true;
    _mouseHookArmedAtTick = Environment.TickCount64 + MouseHookGracePeriodMs;
    LoadingStatusText.Text = string.IsNullOrWhiteSpace(loadingStatus)
      ? LocalizationService.GetString("Bubble_Translating", "Translating…")
      : loadingStatus;
    SpeakButton.Visibility = Visibility.Collapsed;
    UpdateDisplayedText();
    UpdateRetranslateButton();
    UpdateDynamicStrip();
    ShowAndPlace(selectionPx);
  }

  public void SetLoadingStatus(string statusText)
  {
    if (!_isLoading || string.IsNullOrWhiteSpace(statusText))
      return;

    LoadingStatusText.Text = statusText;
    if (IsVisible)
      ShowAndPlace(_selectionPx);
  }

  public void SetTranslation(
    Rectangle selectionPx,
    string translated,
    string originalText,
    string? fullTranslation = null,
    string? sourceLanguage = null,
    string? targetLanguage = null)
  {
    _selectionPx = selectionPx;
    _translationDisplay = string.IsNullOrWhiteSpace(translated) ? "(no text)" : translated;
    _translationCopyText = string.IsNullOrWhiteSpace(fullTranslation) ? _translationDisplay : fullTranslation;
    _originalCopyText = originalText ?? string.Empty;
    _sourceLanguage = sourceLanguage;
    if (!string.IsNullOrWhiteSpace(targetLanguage))
      _currentTargetLanguage = targetLanguage;
    _showingOriginal = false;
    _isLoading = false;

    UpdateDisplayedText();
    TranslationScrollViewer.ScrollToHome();
    SpeakButton.Visibility = string.IsNullOrWhiteSpace(_originalCopyText) ? Visibility.Collapsed : Visibility.Visible;
    UpdateRetranslateButton();
    UpdateDynamicStrip();
    ShowAndPlace(selectionPx);
  }

  private void ShowAndPlace(Rectangle selectionPx)
  {
    if (!IsVisible)
      Show();

    TryRestartAutoClose();

    var work = _screen.WorkingArea;
    var dpiX = _dpi.DpiScaleX > 0 ? _dpi.DpiScaleX : 1.0;
    var dpiY = _dpi.DpiScaleY > 0 ? _dpi.DpiScaleY : 1.0;
    var workWidthDip = Math.Max(260, work.Width / dpiX);
    var workHeightDip = Math.Max(200, work.Height / dpiY);
    var maxWidthDip = Math.Max(220, Math.Min(workWidthDip - 64, workWidthDip * _bubbleSettings.MaxWidthRatio));
    var maxHeightDip = Math.Max(140, workHeightDip * 0.68);
    MaxWidth = Math.Max(260, workWidthDip - 16);
    MaxHeight = Math.Max(180, workHeightDip - 16);
    TranslationText.MaxWidth = maxWidthDip;
    TranslationScrollViewer.MaxHeight = maxHeightDip;

    // Keep WPF SizeToContent driving the window dimensions so placeholder size never locks
    // the bubble at "…" dimensions when the real translation arrives asynchronously.
    if (SizeToContent != SizeToContent.WidthAndHeight)
    {
      ClearValue(WidthProperty);
      ClearValue(HeightProperty);
      SizeToContent = SizeToContent.WidthAndHeight;
    }

    UpdateLayout();

    var maxBubbleWidthPx = Math.Max(1, work.Width - 16);
    var maxBubbleHeightPx = Math.Max(1, work.Height - 16);
    var bubbleSizePx = new System.Drawing.Size(
      Math.Min(maxBubbleWidthPx, Math.Max(1, (int)Math.Ceiling(ActualWidth * dpiX))),
      Math.Min(maxBubbleHeightPx, Math.Max(1, (int)Math.Ceiling(ActualHeight * dpiY))));

    if (_hwnd != IntPtr.Zero)
    {
      if (_userDragged && NativeMethods.GetWindowRect(_hwnd, out var currentRect))
      {
        var currentScreen = Screen.FromPoint(new System.Drawing.Point(currentRect.Left, currentRect.Top)).WorkingArea;
        const int pad = 8;
        var clampedX = Math.Clamp(currentRect.Left, currentScreen.Left + pad, Math.Max(currentScreen.Left + pad, currentScreen.Right - pad - bubbleSizePx.Width));
        var clampedY = Math.Clamp(currentRect.Top, currentScreen.Top + pad, Math.Max(currentScreen.Top + pad, currentScreen.Bottom - pad - bubbleSizePx.Height));
        _isRepositioning = true;
        try
        {
          NativeMethods.SetWindowPos(_hwnd, HwndTopmost, clampedX, clampedY, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
          _hasPlaced = true;
        }
        finally
        {
          _isRepositioning = false;
        }
        return;
      }

      var pt = BubblePlacementService.Place(selectionPx, bubbleSizePx, work);
      _isRepositioning = true;
      try
      {
        NativeMethods.SetWindowPos(_hwnd, HwndTopmost, pt.X, pt.Y, 0, 0,
          NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        _hasPlaced = true;
      }
      finally
      {
        _isRepositioning = false;
      }
    }
  }

  private void OnBubbleSizeChanged(object sender, SizeChangedEventArgs e)
  {
    if (!_hasPlaced || _isRepositioning || _isDragging || _hwnd == IntPtr.Zero || !IsVisible)
      return;

    if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
      return;

    var dpiX = _dpi.DpiScaleX > 0 ? _dpi.DpiScaleX : 1.0;
    var dpiY = _dpi.DpiScaleY > 0 ? _dpi.DpiScaleY : 1.0;
    var widthPx = (int)Math.Ceiling(e.NewSize.Width * dpiX);
    var heightPx = (int)Math.Ceiling(e.NewSize.Height * dpiY);
    var work = Screen.FromPoint(new System.Drawing.Point(rect.Left, rect.Top)).WorkingArea;
    const int pad = 8;

    var clampedX = Math.Clamp(rect.Left, work.Left + pad, Math.Max(work.Left + pad, work.Right - pad - widthPx));
    var clampedY = Math.Clamp(rect.Top, work.Top + pad, Math.Max(work.Top + pad, work.Bottom - pad - heightPx));

    if (clampedX != rect.Left || clampedY != rect.Top)
    {
      _isRepositioning = true;
      try
      {
        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, clampedX, clampedY, 0, 0,
          NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
      }
      finally
      {
        _isRepositioning = false;
      }
    }
  }

  private void OnBubbleMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
  {
    _hoverLeaveTimer.Stop();
    _autoClose.Stop();
    if (!_isHovered)
    {
      _isHovered = true;
      UpdateDynamicStrip();
    }
  }

  private void OnBubbleMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
  {
    _hoverLeaveTimer.Stop();
    _hoverLeaveTimer.Start();
  }

  private void OnBubblePreviewMouseDown(object sender, MouseButtonEventArgs e)
  {
    if (e.ChangedButton == MouseButton.Middle)
    {
      e.Handled = true;
      TogglePin();
    }
  }

  private void OnBubblePreviewLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (_hwnd == IntPtr.Zero || IsInsideInteractiveElement(e.OriginalSource as DependencyObject))
    {
      _dragPending = false;
      return;
    }

    if (NativeMethods.GetCursorPos(out var cursor) && NativeMethods.GetWindowRect(_hwnd, out var rect))
    {
      _dragPending = true;
      _isDragging = false;
      _dragStartCursor = cursor;
      _dragStartWindowPos = new System.Drawing.Point(rect.Left, rect.Top);
    }
  }

  private void OnBubblePreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
  {
    if (!_dragPending)
      return;

    if (e.LeftButton != MouseButtonState.Pressed)
    {
      EndDrag();
      return;
    }

    if (!NativeMethods.GetCursorPos(out var cur))
      return;

    var dx = cur.X - _dragStartCursor.X;
    var dy = cur.Y - _dragStartCursor.Y;

    if (!_isDragging)
    {
      if (Math.Abs(dx) < 5 && Math.Abs(dy) < 5)
        return;

      _isDragging = true;
      _userDragged = true;
      _autoClose.Stop();
      CaptureMouse();
    }

    _isRepositioning = true;
    try
    {
      NativeMethods.SetWindowPos(
        _hwnd,
        IntPtr.Zero,
        _dragStartWindowPos.X + dx,
        _dragStartWindowPos.Y + dy,
        0,
        0,
        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }
    finally
    {
      _isRepositioning = false;
    }

    e.Handled = true;
  }

  private void OnBubblePreviewLeftButtonUp(object sender, MouseButtonEventArgs e)
  {
    if (!_dragPending)
      return;

    var wasDragging = _isDragging;
    EndDrag();

    if (wasDragging)
    {
      e.Handled = true;
      TryRestartAutoClose();
      return;
    }

    ToggleOriginalDisplay();
  }

  private void OnBubbleLostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
  {
    if (_isDragging)
    {
      EndDrag();
      TryRestartAutoClose();
    }
  }

  private void EndDrag()
  {
    _dragPending = false;
    _isDragging = false;
    if (IsMouseCaptured)
      ReleaseMouseCapture();
  }

  private bool IsInsideInteractiveElement(DependencyObject? source)
  {
    var current = source;
    while (current is not null && !ReferenceEquals(current, this))
    {
      if (ReferenceEquals(current, SpeakButton) ||
          ReferenceEquals(current, DynamicStrip) ||
          current is System.Windows.Controls.Primitives.ButtonBase ||
          current is System.Windows.Controls.Primitives.ScrollBar)
      {
        return true;
      }

      if (current is not Visual and not System.Windows.Media.Media3D.Visual3D)
      {
        current = LogicalTreeHelper.GetParent(current);
        continue;
      }

      current = VisualTreeHelper.GetParent(current);
    }

    return false;
  }

  private void ToggleOriginalDisplay()
  {
    if (_isLoading || string.IsNullOrWhiteSpace(_originalCopyText))
      return;

    _showingOriginal = !_showingOriginal;
    UpdateDisplayedText();
    TranslationScrollViewer.ScrollToHome();
    ShowTransientInfo(
      LocalizationService.GetString(
        _showingOriginal ? "Bubble_ShowingOriginal" : "Bubble_ShowingTranslation",
        _showingOriginal ? "Showing original" : "Showing translation"),
      "\uE8AB");
    ShowAndPlace(_selectionPx);
  }

  private async void OnBubbleRightClick(object? sender, MouseButtonEventArgs e)
  {
    e.Handled = true;
    await CopyCurrentTextAsync();
  }

  private async void OnCopyButtonClick(object sender, RoutedEventArgs e)
  {
    e.Handled = true;
    await CopyCurrentTextAsync();
  }

  private void OnPinButtonClick(object sender, RoutedEventArgs e)
  {
    e.Handled = true;
    TogglePin();
  }

  private void OnClosePinnedClick(object sender, RoutedEventArgs e)
  {
    e.Handled = true;
    Close();
  }

  private async void OnRetranslateClick(object sender, RoutedEventArgs e)
  {
    e.Handled = true;
    await RetranslateToAlternateAsync();
  }

  private void OnDynamicStripMouseDown(object sender, MouseButtonEventArgs e)
  {
    if (e.ChangedButton == MouseButton.Left && _isSpeaking)
    {
      e.Handled = true;
      StopSpeaking(restartAutoClose: true);
    }
    else if (e.ChangedButton == MouseButton.Left)
    {
      // Prevent strip clicks from accidentally toggling original/translation text.
      e.Handled = true;
    }
  }

  private async Task CopyCurrentTextAsync()
  {
    var text = _showingOriginal ? _originalCopyText : _translationCopyText;
    if (string.IsNullOrWhiteSpace(text))
      return;

    try
    {
      if (await ClipboardThread.TrySetTextAsync(text) && IsVisible)
      {
        ShowCopyStatus();
      }
    }
    catch
    {
      // Clipboard may be transiently locked by another app.
    }
  }

  private void ShowCopyStatus()
  {
    _isCopied = true;
    _copyResetTimer.Stop();
    _copyResetTimer.Start();
    UpdateDynamicStrip(triggerCopyAnimation: true);
    FlashConfirmBorder();
  }

  private void TogglePin()
  {
    _isPinned = !_isPinned;
    UpdatePinUi();
    ShowTransientInfo(
      LocalizationService.GetString(
        _isPinned ? "Bubble_Pinned" : "Bubble_Unpinned",
        _isPinned ? "Pinned on screen" : "Unpinned"),
      "\uE718");

    if (_isPinned)
      _autoClose.Stop();
    else
      TryRestartAutoClose();
  }

  private void UpdatePinUi()
  {
    PinnedDot.Visibility = _isPinned ? Visibility.Visible : Visibility.Collapsed;
    ClosePinnedButton.Visibility = _isPinned ? Visibility.Visible : Visibility.Collapsed;
    PinGlyph.Foreground = _isPinned ? PinActiveBrush : PinIdleBrush;
    PinButton.ToolTip = LocalizationService.GetString(
      _isPinned ? "Bubble_UnpinTooltip" : "Bubble_PinTooltip",
      _isPinned ? "Unpin bubble (middle-click)" : "Pin bubble (middle-click)");
  }

  private void UpdateRetranslateButton()
  {
    var canRetranslate = _retranslateAsync is not null && !string.IsNullOrWhiteSpace(_originalCopyText);
    RetranslateButton.Visibility = canRetranslate ? Visibility.Visible : Visibility.Collapsed;
    if (!canRetranslate)
      return;

    var alt = GetAlternateTargetLanguage(_currentTargetLanguage);
    RetranslateLangText.Text = GetShortLanguageBadge(alt);
    RetranslateButton.ToolTip = string.Format(
      LocalizationService.GetString("Bubble_RetranslateTooltip", "Retranslate to {0}"),
      GetLanguageDisplayName(alt));
  }

  private async Task RetranslateToAlternateAsync()
  {
    if (_retranslateAsync is null || string.IsNullOrWhiteSpace(_originalCopyText) || _isLoading)
      return;

    var nextTarget = GetAlternateTargetLanguage(_currentTargetLanguage);
    CancelRetranslate();
    _retranslateCts = new CancellationTokenSource();
    var ct = _retranslateCts.Token;

    _isLoading = true;
    _autoClose.Stop();
    LoadingStatusText.Text = string.Format(
      LocalizationService.GetString("Bubble_RetranslatingTo", "Translating to {0}…"),
      GetLanguageDisplayName(nextTarget));
    UpdateDynamicStrip();

    try
    {
      var translated = await _retranslateAsync(_originalCopyText, nextTarget, ct);
      if (ct.IsCancellationRequested || !IsVisible)
        return;

      _currentTargetLanguage = nextTarget;
      _translationDisplay = string.IsNullOrWhiteSpace(translated) ? "(no text)" : translated;
      _translationCopyText = _translationDisplay;
      _showingOriginal = false;
      UpdateDisplayedText();
      UpdateRetranslateButton();
    }
    catch (OperationCanceledException)
    {
      // Ignored on close or superseding request.
    }
    catch (Exception ex)
    {
      if (!ct.IsCancellationRequested && IsVisible)
      {
        var msg = $"(failed) {ex.Message}";
        _translationDisplay = msg.Length <= 400 ? msg : msg[..400] + "...";
        _translationCopyText = msg;
        _showingOriginal = false;
        UpdateDisplayedText();
      }
    }
    finally
    {
      _isLoading = false;
      UpdateDynamicStrip();
      TryRestartAutoClose();
    }
  }

  private void ShowTransientInfo(string text, string glyph)
  {
    _transientInfoText = text;
    _transientInfoGlyph = glyph;
    _infoResetTimer.Stop();
    _infoResetTimer.Start();
    UpdateDynamicStrip();
  }

  private async void OnSpeakButtonMouseDown(object sender, MouseButtonEventArgs e)
  {
    e.Handled = true;
    await ToggleSpeakAsync();
  }

  private async Task ToggleSpeakAsync()
  {
    if (string.IsNullOrWhiteSpace(_originalCopyText))
      return;

    if (_speech.IsSpeaking)
    {
      StopSpeaking(restartAutoClose: true);
      return;
    }

    SetSpeakingUi(true);
    _autoClose.Stop();
    try
    {
      await _speech.SpeakAsync(_originalCopyText, _sourceLanguage, CancellationToken.None);
    }
    catch
    {
      // Reading is best-effort; ignore synthesis failures.
    }

    if (!_speech.IsSpeaking)
    {
      SetSpeakingUi(false);
      TryRestartAutoClose();
    }
  }

  private void StopSpeaking(bool restartAutoClose)
  {
    _speech.Stop();
    SetSpeakingUi(false);
    if (restartAutoClose)
      TryRestartAutoClose();
  }

  private void OnSpeechCompleted(object? sender, EventArgs e)
  {
    Dispatcher.BeginInvoke(() =>
    {
      SetSpeakingUi(false);
      TryRestartAutoClose();
    });
  }

  private void TryRestartAutoClose()
  {
    if (!IsVisible || _isPinned || _isHovered || _isSpeaking || _isLoading)
    {
      _autoClose.Stop();
      return;
    }

    _autoClose.Stop();
    _autoClose.Start();
  }

  private void SetSpeakingUi(bool speaking)
  {
    _isSpeaking = speaking;
    SpeakButton.Background = speaking ? SpeakActiveBgBrush : SpeakIdleBgBrush;
    SpeakIdleIcon.Visibility = speaking ? Visibility.Collapsed : Visibility.Visible;
    SpeakStopIcon.Visibility = speaking ? Visibility.Visible : Visibility.Collapsed;
    SpeakTooltipText.Text = LocalizationService.GetString(
      speaking ? StopSpeakingTooltipKey : SpeakTooltipKey,
      speaking ? "Stop reading" : "Read original aloud");

    UpdateDynamicStrip();
  }

  private void UpdateDynamicStrip(bool triggerCopyAnimation = false)
  {
    StripLoadingContent.Visibility = Visibility.Collapsed;
    StripSpeakingContent.Visibility = Visibility.Collapsed;
    CopyStatusBadge.Visibility = Visibility.Collapsed;
    StripInfoContent.Visibility = Visibility.Collapsed;
    StripHoverActions.Visibility = Visibility.Collapsed;

    var shouldOpen = false;
    var targetColor = StripObsidianColor;
    var showShimmer = false;
    var runEq = false;

    if (_isLoading)
    {
      shouldOpen = true;
      targetColor = StripObsidianColor;
      showShimmer = true;
      StripLoadingContent.Visibility = Visibility.Visible;
    }
    else if (_isSpeaking && _isCopied)
    {
      shouldOpen = true;
      targetColor = StripBothColor;
      showShimmer = true;
      runEq = true;
      StripSpeakingContent.Visibility = Visibility.Visible;
      SpeakingStatusText.Text = LocalizationService.GetString("Bubble_SpeakingShort", "Reading");
      SpeakingStopHint.Visibility = Visibility.Collapsed;
      SpeakingCopiedBadge.Visibility = Visibility.Visible;
    }
    else if (_isCopied)
    {
      shouldOpen = true;
      targetColor = StripCopiedColor;
      CopyStatusBadge.Visibility = Visibility.Visible;
      if (triggerCopyAnimation)
        AnimateCheckmark();
    }
    else if (_isSpeaking)
    {
      shouldOpen = true;
      targetColor = StripObsidianColor;
      showShimmer = true;
      runEq = true;
      StripSpeakingContent.Visibility = Visibility.Visible;
      SpeakingStatusText.Text = LocalizationService.GetString("Bubble_Speaking", "Reading original aloud");
      SpeakingStopHint.Visibility = Visibility.Visible;
      SpeakingCopiedBadge.Visibility = Visibility.Collapsed;
    }
    else if (!string.IsNullOrEmpty(_transientInfoText))
    {
      shouldOpen = true;
      targetColor = StripInfoColor;
      StripInfoGlyph.Text = _transientInfoGlyph;
      StripInfoText.Text = _transientInfoText;
      StripInfoContent.Visibility = Visibility.Visible;
    }
    else if (_isHovered && (!string.IsNullOrWhiteSpace(_translationCopyText) || !string.IsNullOrWhiteSpace(_originalCopyText)))
    {
      shouldOpen = true;
      targetColor = StripHoverColor;
      StripHoverActions.Visibility = Visibility.Visible;
    }

    AnimateStripColor(targetColor);
    SetShimmerActive(showShimmer);
    SetEqActive(runEq);
    AnimateStripVisibility(shouldOpen);
  }

  private void AnimateStripVisibility(bool open)
  {
    if (_stripOpen == open && Math.Abs(DynamicStrip.Height - (open ? StripExpandedHeight : 0)) < 0.5)
      return;

    _stripOpen = open;
    var heightAnim = new DoubleAnimation
    {
      To = open ? StripExpandedHeight : 0,
      Duration = TimeSpan.FromMilliseconds(open ? 260 : 190),
      EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };
    var opacityAnim = new DoubleAnimation
    {
      To = open ? 1 : 0,
      Duration = TimeSpan.FromMilliseconds(open ? 200 : 150),
      EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };

    DynamicStrip.BeginAnimation(HeightProperty, heightAnim);
    DynamicStrip.BeginAnimation(OpacityProperty, opacityAnim);
  }

  private void AnimateStripColor(WpfColor targetColor)
  {
    var colorAnim = new ColorAnimation
    {
      To = targetColor,
      Duration = TimeSpan.FromMilliseconds(220),
      EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };
    DynamicStripBrush.BeginAnimation(SolidColorBrush.ColorProperty, colorAnim);
  }

  private void AnimateCheckmark()
  {
    var anim = new DoubleAnimation
    {
      From = 20,
      To = 0,
      Duration = TimeSpan.FromMilliseconds(300),
      EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };
    CopiedCheckPath.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, anim);
  }

  private void FlashConfirmBorder()
  {
    var brush = new SolidColorBrush(CopyGlowBorderColor);
    Chrome.BorderBrush = brush;
    var anim = new ColorAnimation
    {
      From = CopyGlowBorderColor,
      To = _baseBorderColor,
      Duration = TimeSpan.FromMilliseconds(650),
      EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };
    brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
  }

  private void SetEqActive(bool active)
  {
    if (_eqRunning == active)
      return;

    _eqRunning = active;
    if (active)
    {
      StartEqBarAnim(EqScale1, 0.28, 1.0, 380, 0);
      StartEqBarAnim(EqScale2, 0.34, 1.0, 310, 80);
      StartEqBarAnim(EqScale3, 0.24, 1.0, 270, 150);
      StartEqBarAnim(EqScale4, 0.36, 0.96, 350, 45);
      StartEqBarAnim(EqScale5, 0.30, 0.92, 410, 190);
    }
    else
    {
      EqScale1.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      EqScale2.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      EqScale3.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      EqScale4.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      EqScale5.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }
  }

  private static void StartEqBarAnim(ScaleTransform target, double from, double to, int durationMs, int beginMs)
  {
    var anim = new DoubleAnimation
    {
      From = from,
      To = to,
      Duration = TimeSpan.FromMilliseconds(durationMs),
      BeginTime = TimeSpan.FromMilliseconds(beginMs),
      AutoReverse = true,
      RepeatBehavior = RepeatBehavior.Forever,
      EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
    };
    target.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
  }

  private void SetShimmerActive(bool active)
  {
    if (_shimmerRunning == active)
      return;

    _shimmerRunning = active;
    if (active)
    {
      StripShimmer.Visibility = Visibility.Visible;
      var anim = new DoubleAnimation
      {
        From = -120,
        To = 360,
        Duration = TimeSpan.FromMilliseconds(1600),
        RepeatBehavior = RepeatBehavior.Forever,
        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
      };
      ShimmerTranslate.BeginAnimation(TranslateTransform.XProperty, anim);
    }
    else
    {
      ShimmerTranslate.BeginAnimation(TranslateTransform.XProperty, null);
      StripShimmer.Visibility = Visibility.Collapsed;
    }
  }

  private void CancelRetranslate()
  {
    var cts = Interlocked.Exchange(ref _retranslateCts, null);
    if (cts is null)
      return;

    try { cts.Cancel(); } catch { }
    finally { cts.Dispose(); }
  }

  protected override void OnClosed(EventArgs e)
  {
    _autoClose.Stop();
    _hoverLeaveTimer.Stop();
    _copyResetTimer.Stop();
    _infoResetTimer.Stop();
    SetEqActive(false);
    SetShimmerActive(false);
    CancelRetranslate();
    RemoveMouseHook();
    _speech.Dispose();
    base.OnClosed(e);
  }

  private void UpdateDisplayedText()
  {
    var text = _showingOriginal ? _originalCopyText : _translationDisplay;
    if (string.IsNullOrWhiteSpace(text))
      text = "(no text)";
    TranslationText.Text = text;
  }

  private void EnsureMouseHook()
  {
    if (_mouseHook != IntPtr.Zero)
      return;

    _mouseHookProc = LowLevelMouseHook;
    _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseHookProc, IntPtr.Zero, 0);
  }

  private void RemoveMouseHook()
  {
    if (_mouseHook == IntPtr.Zero)
      return;

    try { NativeMethods.UnhookWindowsHookEx(_mouseHook); } catch { }
    _mouseHook = IntPtr.Zero;
    _mouseHookProc = null;
  }

  private IntPtr LowLevelMouseHook(int code, IntPtr wParam, IntPtr lParam)
  {
    if (code >= 0 && IsVisible && !_isPinned && Environment.TickCount64 >= _mouseHookArmedAtTick)
    {
      var msg = wParam.ToInt32();
      if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN)
      {
        var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        if (!IsPointInsideWindow(data.pt))
        {
          Dispatcher.BeginInvoke(() =>
          {
            if (IsVisible && !_isPinned)
              Close();
          });
        }
      }
    }

    return NativeMethods.CallNextHookEx(_mouseHook, code, wParam, lParam);
  }

  private bool IsPointInsideWindow(NativeMethods.POINT pt)
  {
    if (_hwnd == IntPtr.Zero)
      return false;

    if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
      return false;

    return pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
  }
}
