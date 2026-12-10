using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Screen = System.Windows.Forms.Screen;
using WinPoint = System.Drawing.Point;
using WinRect = System.Drawing.Rectangle;
using WinSize = System.Drawing.Size;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushConverter = System.Windows.Media.BrushConverter;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfTextElement = System.Windows.Documents.TextElement;

namespace ScreenTranslator.Windows;

public sealed partial class LookupBubbleWindow : Window
{
  private static readonly WpfBrush StatusNormalBrush = CreateFrozenBrush(0xFF, 0x00, 0x67, 0xC0);
  private static readonly WpfBrush StatusRunningBrush = CreateFrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
  private static readonly WpfBrush StatusErrorBrush = CreateFrozenBrush(0xFF, 0xEF, 0x44, 0x44);
  private static readonly System.Windows.Media.Color DockNormalColor = System.Windows.Media.Color.FromRgb(0x18, 0x18, 0x1B);
  private static readonly System.Windows.Media.Color DockVoiceColor = System.Windows.Media.Color.FromRgb(0x14, 0x14, 0x16);
  private static readonly System.Windows.Media.Color DockErrorColor = System.Windows.Media.Color.FromRgb(0x2A, 0x14, 0x17);
  private static readonly WpfBrush CopyIdleBrush = CreateFrozenBrush(0xFF, 0xD1, 0xD5, 0xDB);
  private static readonly WpfBrush CopySuccessBrush = CreateFrozenBrush(0xFF, 0x6E, 0xE7, 0xB7);
  private static readonly WpfBrush CurrencyActiveBg = CreateFrozenBrush(0xFF, 0x00, 0x67, 0xC0);
  private static readonly WpfBrush CurrencyActiveFg = CreateFrozenBrush(0xFF, 0xFF, 0xFF, 0xFF);
  private static readonly WpfBrush CurrencyIdleBg = CreateFrozenBrush(0x18, 0x80, 0x80, 0x80);
  private static readonly WpfBrush CurrencyIdleFg = CreateFrozenBrush(0xFF, 0x00, 0x67, 0xC0);
  private static readonly string[] QuickCurrencyCodes = ["CNY", "USD", "EUR", "JPY"];

  private static WpfBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
  {
    var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
    brush.Freeze();
    return brush;
  }

  private readonly DispatcherTimer _dismissTimer;
  private readonly DispatcherTimer _hoverLeaveTimer;
  private readonly DispatcherTimer _voiceReleaseTimer;
  private readonly DispatcherTimer _foregroundTimer;
  private readonly DispatcherTimer _copyResetTimer;
  private readonly Func<IntPtr> _getForegroundWindow;
  private readonly double _configuredWidth;
  private WinRect _anchor;
  private WinPoint _placedPos;
  private IntPtr _hwnd;
  private IntPtr _foregroundWindow;
  private IntPtr _mouseHook;
  private NativeMethods.LowLevelMouseProc? _mouseHookProc;
  private int _visibilityVersion;
  private bool _placed;
  private bool _placing;
  private bool _dragPending;
  private bool _isDragging;
  private bool _userDragged;
  private NativeMethods.POINT _dragStartCursor;
  private WinPoint _dragStartWindowPos;
  private bool _hoverVisible;
  private bool _expanded;
  private bool _queryRunning;
  private bool _selecting;
  private bool _supplementing;
  private bool _canSubmitSelections;
  private bool _selectionPreviewExpanded;
  private bool _retryAvailable;
  private bool _recording;
  private bool _voiceEqRunning;
  private bool _copiedFeedback;
  private bool _textFollowUpExpanded;
  private bool _historyExpanded;
  private int _voiceMouseKey;
  private string _voiceTranscript = string.Empty;
  private string? _voiceStatus;
  private WpfButton? _voiceHoldButton;
  private TaskCompletionSource<bool>? _voiceHold;
  private LookupAnswer _answer = new("…");
  private IReadOnlyList<LookupInput> _supplementSelections = [];
  private IReadOnlyList<LookupHistoryEntry> _recentHistory = [];
  private Dictionary<LookupInput, SelectionPreviewRow> _selectionPreviewRows = new(ReferenceEqualityComparer.Instance);

  internal event EventHandler? AddSelectionRequested;
  internal event EventHandler? SubmitSelectionsRequested;
  internal event EventHandler? CancelSelectionsRequested;
  internal event Action<LookupInput>? RemoveSelectionRequested;
  internal event EventHandler? RetryRequested;
  internal event Action<Task<bool>>? VoiceHoldStarted;
  internal event Action<Task<bool>>? VoiceRetryHoldStarted;
  internal event Action<string>? CurrencySwitchRequested;
  internal event Action<string>? TextFollowUpRequested;
  internal event Action<LookupHistoryEntry>? HistoryEntrySelected;

  internal LookupBubbleWindow(LookupSettings settings, BubbleSettings? appearance, Func<IntPtr>? getForegroundWindow = null)
  {
    InitializeComponent();
    _getForegroundWindow = getForegroundWindow ?? NativeMethods.GetForegroundWindow;
    appearance ??= new BubbleSettings();
    _configuredWidth = Clamp(settings.MaxWidth, 200, 640, 350);
    var pad = Clamp(settings.Padding, 4, 24, 12);
    ContentBorder.Padding = new Thickness(pad, Math.Max(8, pad - 1), pad, Math.Max(8, pad - 1));
    var radius = Clamp(appearance.CornerRadius, 0, 24, 10);
    Chrome.CornerRadius = new CornerRadius(radius);
    var innerRadius = Math.Max(0, radius - 1);
    Actions.CornerRadius = new CornerRadius(0, 0, innerRadius, innerRadius);
    try
    {
      Chrome.Background = BubbleSkinService.CreateBackground(appearance);
    }
    catch
    {
      Chrome.Background = ToBrush(appearance.BackgroundColor, Chrome.Background);
    }
    Chrome.BorderBrush = ToBrush(appearance.BorderColor, Chrome.BorderBrush);
    Chrome.SetValue(WpfTextElement.ForegroundProperty, ToBrush(appearance.TextColor, Summary.Foreground));
    var resolvedFont = !string.IsNullOrWhiteSpace(settings.FontFamily) ? settings.FontFamily : appearance.FontFamily;
    Chrome.SetValue(WpfTextElement.FontFamilyProperty, BubbleSkinService.CreateFontFamily(resolvedFont));
    Summary.FontSize = Clamp(settings.FontSize, 11, 24, 14);
    Summary.LineHeight = Math.Ceiling(Summary.FontSize * 1.42);
    Summary.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

    _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
    _dismissTimer.Tick += (_, _) => Close();
    _hoverLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
    _hoverLeaveTimer.Tick += OnHoverLeaveTimerTick;
    _voiceReleaseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
    _voiceReleaseTimer.Tick += OnVoiceReleaseTimerTick;
    _foregroundTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
    _foregroundTimer.Tick += (_, _) => CheckForegroundWindow();
    _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
    _copyResetTimer.Tick += (_, _) =>
    {
      _copyResetTimer.Stop();
      _copiedFeedback = false;
      UpdateCopyAnswerButton();
    };
    MouseEnter += OnBubbleMouseEnter;
    MouseLeave += OnBubbleMouseLeave;
    PreviewMouseLeftButtonDown += OnBubblePreviewLeftButtonDown;
    PreviewMouseMove += OnBubblePreviewMouseMove;
    PreviewMouseLeftButtonUp += OnBubblePreviewLeftButtonUp;
    LostMouseCapture += OnBubbleLostMouseCapture;
    SizeChanged += (_, _) => Place(reanchor: false);
    DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(() => Place(reanchor: false)));
    IsVisibleChanged += (_, _) =>
    {
      if (!IsVisible)
      {
        StopDismissalMonitoring();
        FinishVoiceHold(send: false);
      }
      else if (!_placing)
      {
        StartDismissalMonitoring();
      }
      if (!_placing)
        Refresh();
    };
    Refresh();
  }

  internal void ShowAt(WinRect anchor)
  {
    _anchor = anchor;
    _userDragged = false;
    var work = Screen.FromRectangle(_anchor).WorkingArea;
    var dpi = ScreenMetricsService.GetDpiScaleForBounds(work);
    MaxWidth = Math.Min(_configuredWidth, Math.Max(1, (work.Width - 16) / dpi.DpiScaleX));
    if (!IsVisible)
    {
      _placing = true;
      _hoverVisible = false;
      _hoverLeaveTimer.Stop();
      Opacity = 0;
      Left = (work.Left + 8) / dpi.DpiScaleX;
      Top = (work.Top + 8) / dpi.DpiScaleY;
      Show();
      UpdateLayout();
      _placing = false;
      Place(reanchor: true);
      Opacity = 1;
      StartDismissalMonitoring();
      Refresh();
      return;
    }

    _hoverVisible = false;
    _hoverLeaveTimer.Stop();
    UpdateLayout();
    Place(reanchor: true);
    Refresh();
  }

  internal void SetAnswer(LookupAnswer answer)
  {
    if (SameAnswer(_answer, answer))
      return;
    _answer = answer;
    Refresh();
  }

  internal void SetQueryRunning(bool active)
  {
    _queryRunning = active;
    Refresh();
  }

  internal void SetSelecting(bool active)
  {
    _selecting = active;
    Refresh();
  }

  internal void SetSupplementMode(IReadOnlyList<LookupInput>? selections, bool canSubmit = false, string? lookupHotkey = null)
  {
    var wasSupplementing = _supplementing;
    _supplementing = selections is not null;
    _supplementSelections = selections ?? [];
    _canSubmitSelections = canSubmit && selections is { Count: > 0 };
    SupplementStatus.Text = selections is { Count: var count }
      ? string.IsNullOrWhiteSpace(lookupHotkey)
        ? string.Format(LocalizationService.S("Lookup_SupplementCount", "Selected {0}"), count)
        : string.Format(LocalizationService.S("Lookup_SupplementShortcut", "Selected {0} · Add with {1}"), count, lookupHotkey)
      : string.Empty;
    if (!_supplementing)
      ClearSelectionPreview();
    else if (_selectionPreviewExpanded)
      UpdateSelectionPreview();

    if (wasSupplementing != _supplementing)
    {
      AddSelectionButton.SetResourceReference(WpfButton.ContentProperty,
        _supplementing ? "Lookup_AddAnotherSelection" : "Lookup_AddSelection");
      if (_supplementing)
      {
        StopDismissalMonitoring();
        FinishVoiceHold(send: false);
      }
      else if (IsVisible)
      {
        StartDismissalMonitoring();
      }
    }

    Refresh();
  }

  internal void SetRetryAvailable(bool available)
  {
    _retryAvailable = available;
    Refresh();
  }

  internal void SetVoiceTranscript(string transcript)
  {
    if (_voiceTranscript == transcript)
      return;
    _voiceTranscript = transcript;
    VoiceTranscriptText.Text = transcript;
    Refresh();
  }

  internal void SetVoiceActivity(string? statusKey, bool recording = false)
  {
    _voiceStatus = statusKey is null ? null : LocalizationService.S(statusKey);
    _recording = recording;
    Refresh();
  }

  internal void SetRecentHistory(IReadOnlyList<LookupHistoryEntry> history)
  {
    _recentHistory = history ?? [];
    HistoryList.ItemsSource = _recentHistory.Select(entry =>
    {
      var header = string.IsNullOrWhiteSpace(entry.Question)
        ? entry.InputLabel
        : $"{entry.InputLabel} · {entry.Question}";
      return new HistoryDisplayRow(entry, header, entry.Answer.Summary, entry.Timestamp.ToLocalTime().ToString("HH:mm"));
    }).ToArray();
    if (_recentHistory.Count == 0)
      _historyExpanded = false;
    Refresh();
  }

  internal void CloseHistoryPanel()
  {
    if (!_historyExpanded)
      return;
    _historyExpanded = false;
    Refresh();
  }

  internal void OpenTextFollowUp()
  {
    if (_supplementing || _selecting)
      return;

    _textFollowUpExpanded = true;
    _historyExpanded = false;
    SetNoActivateStyle(enableNoActivate: false);
    Refresh();
    if (IsVisible)
    {
      Activate();
      FollowUpTextBox.Focus();
      FollowUpTextBox.CaretIndex = FollowUpTextBox.Text.Length;
    }
  }

  internal void CloseTextFollowUp()
  {
    if (!_textFollowUpExpanded)
      return;

    _textFollowUpExpanded = false;
    SetNoActivateStyle(enableNoActivate: true);
    Refresh();
  }

  private void SetNoActivateStyle(bool enableNoActivate)
  {
    if (_hwnd == IntPtr.Zero)
      return;

    var style = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
    style |= NativeMethods.WS_EX_TOOLWINDOW;
    if (enableNoActivate)
      style |= NativeMethods.WS_EX_NOACTIVATE;
    else
      style &= ~NativeMethods.WS_EX_NOACTIVATE;

    NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, style);
  }

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);
    _hwnd = new WindowInteropHelper(this).Handle;
    var style = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
    NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, style | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
  }

  protected override void OnClosed(EventArgs e)
  {
    StopDismissalMonitoring();
    FinishVoiceHold(send: false);
    SetVoiceEqActive(false);
    _supplementSelections = [];
    ClearSelectionPreview();
    _dismissTimer.Stop();
    _hoverLeaveTimer.Stop();
    _copyResetTimer.Stop();
    base.OnClosed(e);
  }

  private void StartDismissalMonitoring()
  {
    if (_supplementing || _foregroundTimer.IsEnabled)
      return;

    // A no-activate bubble observes the host window instead of owning keyboard focus.
    _foregroundWindow = _getForegroundWindow();
    _mouseHookProc = LowLevelMouseHook;
    _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseHookProc, IntPtr.Zero, 0);
    _foregroundTimer.Start();
  }

  private void StopDismissalMonitoring()
  {
    _foregroundTimer.Stop();
    _visibilityVersion++;
    if (_mouseHook != IntPtr.Zero)
      NativeMethods.UnhookWindowsHookEx(_mouseHook);
    _mouseHook = IntPtr.Zero;
    _mouseHookProc = null;
  }

  internal void CheckForegroundWindow()
  {
    if (!_foregroundTimer.IsEnabled)
      return;

    var current = _getForegroundWindow();
    if (current == IntPtr.Zero || current == _hwnd)
      return;

    if (_foregroundWindow == IntPtr.Zero)
      _foregroundWindow = current;
    else if (current != _foregroundWindow)
      Close();
  }

  private IntPtr LowLevelMouseHook(int code, IntPtr wParam, IntPtr lParam)
  {
    var message = wParam.ToInt32();
    if (code >= 0 && IsMouseDown(message))
    {
      var input = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
      ObserveMouseInput(message, NativeMethods.GetWindowFromPoint(input.pt));
    }
    return NativeMethods.CallNextHookEx(_mouseHook, code, wParam, lParam);
  }

  internal void ObserveMouseInput(int message, IntPtr targetWindow)
  {
    if (!_foregroundTimer.IsEnabled || !IsMouseDown(message) || targetWindow == _hwnd)
      return;

    var version = _visibilityVersion;
    _ = Dispatcher.BeginInvoke(() =>
    {
      if (IsVisible && version == _visibilityVersion)
        Close();
    });
  }

  private static bool IsMouseDown(int message) =>
    message is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN;

  private void OnBubbleMouseEnter(object? sender, System.Windows.Input.MouseEventArgs e)
  {
    _hoverLeaveTimer.Stop();
    if (_placing || _hoverVisible)
      return;

    _hoverVisible = true;
    Refresh();
  }

  private void OnBubbleMouseLeave(object? sender, System.Windows.Input.MouseEventArgs e)
  {
    if (!_hoverVisible)
      return;

    _hoverLeaveTimer.Stop();
    _hoverLeaveTimer.Start();
  }

  private void OnHoverLeaveTimerTick(object? sender, EventArgs e)
  {
    _hoverLeaveTimer.Stop();
    if (!IsVisible || IsMouseOver || !_hoverVisible)
      return;

    _hoverVisible = false;
    Refresh();
  }

  private void Refresh()
  {
    var hasVoiceTranscript = !string.IsNullOrWhiteSpace(_voiceTranscript);
    var hasCurrency = _answer.Currency is not null;
    var hasDetails = !_supplementing && (hasVoiceTranscript || hasCurrency || _answer.Details.Length > 0 ||
      _answer.Sources is { Count: > 0 } || _answer.Summary.Length > 55);
    var showingDetails = hasDetails && _expanded;
    if (Summary.Text != _answer.Summary)
      Summary.Text = _answer.Summary;
    Summary.MaxHeight = Summary.LineHeight * (showingDetails ? 5 : 2) + 1;
    SummaryButton.Cursor = hasDetails ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
    SummaryButton.ToolTip = hasDetails ? LocalizationService.S(showingDetails ? "Lookup_Collapse" : "Lookup_Expand") : null;
    AutomationProperties.SetName(SummaryButton, _answer.Summary);
    Chevron.Text = showingDetails ? "\uE70E" : "\uE70D";
    Chevron.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
    ChevronPill.Visibility = Chevron.Visibility;
    StatusDot.Fill = _retryAvailable && !_supplementing
      ? StatusErrorBrush
      : _queryRunning ? StatusRunningBrush : StatusNormalBrush;
    if (DetailsText.Text != _answer.Details)
      DetailsText.Text = _answer.Details;
    DetailsText.Visibility = _answer.Details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    UpdateCurrencySwitchChips();
    if (!ReferenceEquals(SourceList.ItemsSource, _answer.Sources))
      SourceList.ItemsSource = _answer.Sources;
    DetailsPanel.Visibility = showingDetails ? Visibility.Visible : Visibility.Collapsed;
    VoiceTranscriptPanel.Visibility = hasVoiceTranscript ? Visibility.Visible : Visibility.Collapsed;

    var supplementVisibility = _supplementing ? Visibility.Visible : Visibility.Collapsed;
    PreviewSelectionsButton.Visibility = supplementVisibility;
    SupplementStatus.Visibility = supplementVisibility;
    PreviewSelectionsButton.IsEnabled = !_selecting;
    PreviewSelectionsButton.ToolTip = _selectionPreviewExpanded
      ? LocalizationService.S("Lookup_HideSelectedContent", "Hide selected content")
      : LocalizationService.S("Lookup_ShowSelectedContent", "Show selected content");
    SelectionPreviewChevron.Text = _selectionPreviewExpanded ? "\uE70E" : "\uE70D";
    SelectionPreviewPanel.Visibility = _selectionPreviewExpanded ? Visibility.Visible : Visibility.Collapsed;
    SelectionPreviewPanel.IsEnabled = !_selecting;
    EmptySelectionPreview.Visibility = _supplementSelections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    SubmitSelectionsButton.Visibility = supplementVisibility;
    CancelSelectionsButton.Visibility = supplementVisibility;
    SubmitSelectionsButton.IsEnabled = _canSubmitSelections && !_selecting;
    CancelSelectionsButton.IsEnabled = !_selecting;
    var showRetry = _retryAvailable && !_supplementing;
    RetryLookupButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
    RetryLookupButton.IsEnabled = showRetry && !_queryRunning && !_selecting && _voiceStatus is null && _voiceHold is null;
    var showOtherActions = _supplementing || _hoverVisible || showingDetails || _voiceStatus is not null || _voiceHold is not null || _textFollowUpExpanded || _historyExpanded;
    Actions.Visibility = showRetry || showOtherActions ? Visibility.Visible : Visibility.Collapsed;
    var compactRetry = showRetry && !showOtherActions;
    AddSelectionButton.Visibility = compactRetry ? Visibility.Collapsed : Visibility.Visible;
    AddSelectionButton.IsEnabled = !_selecting && _voiceStatus is null && _voiceHold is null;
    var canAskText = !_supplementing && !_selecting && !_queryRunning && _voiceStatus is null && _voiceHold is null;
    AskTextButton.Visibility = _supplementing || compactRetry ? Visibility.Collapsed : Visibility.Visible;
    AskTextButton.IsEnabled = canAskText;
    HistoryButton.Visibility = _supplementing || compactRetry || _recentHistory.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    HistoryButton.IsEnabled = !_selecting && _voiceStatus is null && _voiceHold is null;
    HistoryPanel.Visibility = !_supplementing && _historyExpanded && _recentHistory.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    FollowUpRow.Visibility = !_supplementing && _textFollowUpExpanded ? Visibility.Visible : Visibility.Collapsed;
    FollowUpPlaceholder.Visibility = string.IsNullOrEmpty(FollowUpTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    FollowUpSendButton.IsEnabled = canAskText && !string.IsNullOrWhiteSpace(FollowUpTextBox.Text);
    CopyAnswerButton.Visibility = _supplementing || compactRetry || _queryRunning ? Visibility.Collapsed : Visibility.Visible;
    CopyAnswerButton.IsEnabled = !string.IsNullOrWhiteSpace(_answer.Summary);
    UpdateCopyAnswerButton();
    var voiceAvailable = !_supplementing && !_selecting && _voiceStatus is null && _voiceHold is null;
    VoiceButton.Visibility = _supplementing || compactRetry ? Visibility.Collapsed : Visibility.Visible;
    VoiceButton.IsEnabled = voiceAvailable || ReferenceEquals(_voiceHoldButton, VoiceButton);
    VoiceRetryButton.IsEnabled = (showingDetails && hasVoiceTranscript && voiceAvailable) ||
      ReferenceEquals(_voiceHoldButton, VoiceRetryButton);
    VoiceGlyph.Text = _recording ? "\uE71A" : "\uE720";
    var voiceLabel = LocalizationService.S(_recording ? "Lookup_VoiceStop" : "Lookup_VoiceStart");
    VoiceButton.ToolTip = voiceLabel;
    AutomationProperties.SetName(VoiceButton, voiceLabel);
    VoiceRetryButton.ToolTip = LocalizationService.S(ReferenceEquals(_voiceHoldButton, VoiceRetryButton)
      ? "Lookup_VoiceStop" : "Lookup_VoiceRetry");
    var activity = _voiceStatus ?? string.Empty;
    if (ActivityText.Text != activity)
      ActivityText.Text = activity;
    var hasActivity = _voiceStatus is not null;
    ActivityText.Visibility = hasActivity ? Visibility.Visible : Visibility.Collapsed;
    RecordingDot.Visibility = _recording ? Visibility.Visible : Visibility.Collapsed;
    VoiceEqBars.Visibility = _recording ? Visibility.Visible : Visibility.Collapsed;
    VoiceActivityRow.Visibility = hasActivity || _recording ? Visibility.Visible : Visibility.Collapsed;
    SetVoiceEqActive(_recording);
    DockBrush.Color = showRetry ? DockErrorColor : _recording ? DockVoiceColor : DockNormalColor;

    _dismissTimer.Stop();
    if (IsVisible && !_supplementing && !_hoverVisible && !showingDetails && !_queryRunning && !_selecting &&
        !_isDragging && !_textFollowUpExpanded && !_historyExpanded && _voiceStatus is null && _voiceHold is null)
      _dismissTimer.Start();
  }

  private void Place(bool reanchor)
  {
    if (_placing || _isDragging || _hwnd == IntPtr.Zero || !IsVisible || ActualWidth < 1 || ActualHeight < 1)
      return;

    var hasRect = NativeMethods.GetWindowRect(_hwnd, out var currentRect);
    var work = _userDragged && hasRect
      ? Screen.FromPoint(new WinPoint(currentRect.Left, currentRect.Top)).WorkingArea
      : Screen.FromRectangle(_anchor).WorkingArea;
    var dpi = ScreenMetricsService.GetDpiScale(this);
    // SizeChanged sees the new WPF size before SizeToContent updates the native window.
    var widthPx = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
    var heightPx = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
    var size = new WinSize(Math.Min(work.Width - 16, widthPx), Math.Min(work.Height - 16, heightPx));
    if (size.Width < 1 || size.Height < 1)
      return;

    var keepAnchor = !reanchor && _placed && (_userDragged || _supplementing || _hoverVisible || _expanded || _textFollowUpExpanded || _historyExpanded || _voiceStatus is not null);
    var position = keepAnchor
      ? ClampToWorkingArea(hasRect ? currentRect.Left : _placedPos.X, hasRect ? currentRect.Top : _placedPos.Y, size, work)
      : BubblePlacementService.Place(_anchor, size, work);

    _placed = true;
    _placedPos = position;
    if (!hasRect || currentRect.Left != position.X || currentRect.Top != position.Y)
    {
      NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, position.X, position.Y, 0, 0,
        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOSIZE);
    }
  }

  internal static WinPoint ClampToWorkingArea(int x, int y, WinSize size, WinRect work, int padPx = 8)
  {
    var maxX = Math.Max(work.Left + padPx, work.Right - padPx - size.Width);
    var maxY = Math.Max(work.Top + padPx, work.Bottom - padPx - size.Height);
    return new WinPoint(Math.Clamp(x, work.Left + padPx, maxX), Math.Clamp(y, work.Top + padPx, maxY));
  }

  private static bool SameAnswer(LookupAnswer a, LookupAnswer b)
  {
    if (a.Summary != b.Summary || a.Details != b.Details || a.CurrencyConverted != b.CurrencyConverted ||
        a.Currency?.TargetCurrency != b.Currency?.TargetCurrency || a.Currency?.OriginalAmount != b.Currency?.OriginalAmount)
      return false;

    var left = a.Sources;
    var right = b.Sources;
    if (ReferenceEquals(left, right))
      return true;
    if ((left?.Count ?? 0) != (right?.Count ?? 0))
      return false;
    if (left is null || right is null)
      return true;

    for (var i = 0; i < left.Count; i++)
    {
      if (left[i] != right[i])
        return false;
    }
    return true;
  }

  private void OnBubblePreviewLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
  {
    if (_hwnd == IntPtr.Zero || _voiceHold is not null || IsNonDragControl(e.OriginalSource as DependencyObject))
    {
      _dragPending = false;
      return;
    }

    if (NativeMethods.GetCursorPos(out var cursor) && NativeMethods.GetWindowRect(_hwnd, out var rect))
    {
      _dragPending = true;
      _isDragging = false;
      _dragStartCursor = cursor;
      _dragStartWindowPos = new WinPoint(rect.Left, rect.Top);
    }
  }

  private void OnBubblePreviewMouseMove(object sender, WpfMouseEventArgs e)
  {
    if (!_dragPending)
      return;

    if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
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
      _dismissTimer.Stop();
      CaptureMouse();
    }

    var nextX = _dragStartWindowPos.X + dx;
    var nextY = _dragStartWindowPos.Y + dy;
    _placedPos = new WinPoint(nextX, nextY);
    NativeMethods.SetWindowPos(
      _hwnd,
      IntPtr.Zero,
      nextX,
      nextY,
      0,
      0,
      NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    e.Handled = true;
  }

  private void OnBubblePreviewLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
  {
    if (!_dragPending)
      return;

    var wasDragging = _isDragging;
    EndDrag();

    if (wasDragging)
    {
      e.Handled = true;
      Refresh();
    }
  }

  private void OnBubbleLostMouseCapture(object sender, WpfMouseEventArgs e)
  {
    if (_isDragging)
    {
      EndDrag();
      Refresh();
    }
  }

  private void EndDrag()
  {
    _dragPending = false;
    _isDragging = false;
    if (IsMouseCaptured)
      ReleaseMouseCapture();
  }

  private bool IsNonDragControl(DependencyObject? source)
  {
    var current = source;
    while (current is not null && !ReferenceEquals(current, this))
    {
      if (current is System.Windows.Controls.Primitives.ScrollBar or System.Windows.Controls.Primitives.TextBoxBase)
        return true;

      if (current is System.Windows.Controls.Primitives.ButtonBase button && !ReferenceEquals(button, SummaryButton))
        return true;

      if (current is not Visual and not System.Windows.Media.Media3D.Visual3D)
      {
        current = LogicalTreeHelper.GetParent(current);
        continue;
      }

      current = VisualTreeHelper.GetParent(current);
    }

    return false;
  }

  private void ToggleDetails_Click(object sender, RoutedEventArgs e)
  {
    if (Chevron.Visibility != Visibility.Visible)
      return;

    _expanded = !_expanded;
    Refresh();
  }

  private void ToggleSelectionPreview_Click(object sender, RoutedEventArgs e)
  {
    if (!_supplementing || _selecting)
      return;

    _selectionPreviewExpanded = !_selectionPreviewExpanded;
    if (_selectionPreviewExpanded)
      UpdateSelectionPreview();
    Refresh();
  }

  private void UpdateSelectionPreview()
  {
    var previews = new Dictionary<LookupInput, SelectionPreviewRow>(ReferenceEqualityComparer.Instance);
    var rows = new List<SelectionPreviewRow>(_supplementSelections.Count);
    foreach (var input in _supplementSelections)
    {
      if (!_selectionPreviewRows.TryGetValue(input, out var row))
      {
        var thumbnail = input.Image is { Length: > 0 } image ? DecodeSelectionThumbnail(image) : null;
        var text = !string.IsNullOrWhiteSpace(input.Text)
          ? input.Text
          : thumbnail is null ? LocalizationService.S("Lookup_SelectionPreviewUnavailable", "Preview unavailable") : null;
        row = new SelectionPreviewRow(input, thumbnail, text);
      }
      previews[input] = row;
      rows.Add(row);
    }
    _selectionPreviewRows = previews;
    SelectionPreviewList.ItemsSource = rows;
  }

  private void ClearSelectionPreview()
  {
    _selectionPreviewExpanded = false;
    _selectionPreviewRows.Clear();
    SelectionPreviewList.ItemsSource = null;
  }

  private static BitmapSource? DecodeSelectionThumbnail(byte[] image)
  {
    const int maxEdge = 240;
    try
    {
      using var metadataStream = new MemoryStream(image, writable: false);
      var frame = BitmapDecoder.Create(metadataStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
      using var stream = new MemoryStream(image, writable: false);
      var thumbnail = new BitmapImage();
      thumbnail.BeginInit();
      thumbnail.CacheOption = BitmapCacheOption.OnLoad;
      thumbnail.StreamSource = stream;
      if (frame.PixelWidth >= frame.PixelHeight)
        thumbnail.DecodePixelWidth = Math.Min(frame.PixelWidth, maxEdge);
      else
        thumbnail.DecodePixelHeight = Math.Min(frame.PixelHeight, maxEdge);
      thumbnail.EndInit();
      thumbnail.Freeze();
      return thumbnail;
    }
    catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException or ArgumentException or COMException)
    {
      return null;
    }
  }

  private void RemoveSelection_Click(object sender, RoutedEventArgs e)
  {
    if (_supplementing && _selectionPreviewExpanded && !_selecting && sender is WpfButton { Tag: LookupInput input })
      RemoveSelectionRequested?.Invoke(input);
  }

  private void RetryLookup_Click(object sender, RoutedEventArgs e)
  {
    if (RetryLookupButton.IsEnabled)
      RetryRequested?.Invoke(this, EventArgs.Empty);
  }

  private void AddSelection_Click(object sender, RoutedEventArgs e)
  {
    CloseTextFollowUp();
    _historyExpanded = false;
    AddSelectionRequested?.Invoke(this, EventArgs.Empty);
  }

  private void AskText_Click(object sender, RoutedEventArgs e)
  {
    if (_textFollowUpExpanded)
      CloseTextFollowUp();
    else
      OpenTextFollowUp();
  }

  private void ToggleHistory_Click(object sender, RoutedEventArgs e)
  {
    if (_recentHistory.Count == 0 || _supplementing)
      return;

    _historyExpanded = !_historyExpanded;
    if (_historyExpanded)
      CloseTextFollowUp();
    Refresh();
  }

  private void HistoryItem_Click(object sender, RoutedEventArgs e)
  {
    if (sender is WpfButton { Tag: LookupHistoryEntry entry })
      HistoryEntrySelected?.Invoke(entry);
  }

  private void FollowUpTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
  {
    FollowUpPlaceholder.Visibility = string.IsNullOrEmpty(FollowUpTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    FollowUpSendButton.IsEnabled = !_queryRunning && !_selecting && !string.IsNullOrWhiteSpace(FollowUpTextBox.Text);
  }

  private void FollowUpTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
  {
    if (e.Key == System.Windows.Input.Key.Enter)
    {
      SubmitTextFollowUp();
      e.Handled = true;
    }
    else if (e.Key == System.Windows.Input.Key.Escape)
    {
      CloseTextFollowUp();
      e.Handled = true;
    }
  }

  private void FollowUpSend_Click(object sender, RoutedEventArgs e)
  {
    SubmitTextFollowUp();
  }

  internal void SubmitTextFollowUp()
  {
    var text = FollowUpTextBox.Text?.Trim();
    if (string.IsNullOrWhiteSpace(text) || _queryRunning || _selecting)
      return;

    FollowUpTextBox.Text = string.Empty;
    CloseTextFollowUp();
    TextFollowUpRequested?.Invoke(text);
  }

  private void SubmitSelections_Click(object sender, RoutedEventArgs e) => SubmitSelectionsRequested?.Invoke(this, EventArgs.Empty);

  private void CancelSelections_Click(object sender, RoutedEventArgs e) => CancelSelectionsRequested?.Invoke(this, EventArgs.Empty);

  private void Voice_PreviewMouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
  {
    e.Handled = true;
    if (_voiceHold is not null || sender is not WpfButton { IsEnabled: true } button)
      return;

    var started = ReferenceEquals(button, VoiceRetryButton) ? VoiceRetryHoldStarted : VoiceHoldStarted;
    if (started is null)
      return;
    var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    _voiceHold = hold;
    _voiceHoldButton = button;
    _voiceMouseKey = NativeMethods.GetSystemMetrics(NativeMethods.SM_SWAPBUTTON) != 0
      ? NativeMethods.VK_RBUTTON : NativeMethods.VK_LBUTTON;
    button.CaptureMouse();
    if (!ReferenceEquals(_voiceHold, hold))
      return;

    if (e.StylusDevice is null)
      _voiceReleaseTimer.Start();
    Refresh();
    started(hold.Task);
  }

  private void Voice_PreviewMouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
  {
    e.Handled = true;
    if (ReferenceEquals(sender, _voiceHoldButton))
      FinishVoiceHold(send: true);
  }

  private void Voice_LostMouseCapture(object sender, WpfMouseEventArgs e)
  {
    if (ReferenceEquals(sender, _voiceHoldButton))
      FinishVoiceHold(send: false);
  }

  private void OnVoiceReleaseTimerTick(object? sender, EventArgs e)
  {
    // The bubble does not activate, so the mouse-up can be delivered to another window.
    if ((NativeMethods.GetAsyncKeyState(_voiceMouseKey) & 0x8000) == 0)
      FinishVoiceHold(send: true);
  }

  private void FinishVoiceHold(bool send)
  {
    if (_voiceHold is not { } hold)
      return;

    var button = _voiceHoldButton;
    _voiceHold = null;
    _voiceHoldButton = null;
    _voiceReleaseTimer.Stop();
    hold.TrySetResult(send);
    if (button?.IsMouseCaptured == true)
      button.ReleaseMouseCapture();
    if (IsVisible)
      Refresh();
  }

  private void Close_Click(object sender, RoutedEventArgs e) => Close();

  private async void CopyAnswer_Click(object sender, RoutedEventArgs e)
  {
    var text = _expanded && !string.IsNullOrWhiteSpace(_answer.Details)
      ? $"{_answer.Summary}{Environment.NewLine}{_answer.Details}"
      : _answer.Summary;
    if (string.IsNullOrWhiteSpace(text))
      return;

    try
    {
      if (await ClipboardThread.TrySetTextAsync(text) && IsVisible)
      {
        _copiedFeedback = true;
        UpdateCopyAnswerButton();
        _copyResetTimer.Stop();
        _copyResetTimer.Start();
      }
    }
    catch
    {
      // Clipboard may be transiently busy.
    }
  }

  private void UpdateCopyAnswerButton()
  {
    CopyAnswerButton.Content = _copiedFeedback
      ? "✓ " + LocalizationService.GetString("Bubble_CopyStatus", "Copied")
      : LocalizationService.GetString("Screenshot_Copy", "Copy");
    CopyAnswerButton.Foreground = _copiedFeedback ? CopySuccessBrush : CopyIdleBrush;
  }

  private void SetVoiceEqActive(bool active)
  {
    if (_voiceEqRunning == active)
      return;

    _voiceEqRunning = active;
    if (active)
    {
      StartEqBar(LookupEq1, 0.28, 1.0, 360, 0);
      StartEqBar(LookupEq2, 0.34, 1.0, 300, 75);
      StartEqBar(LookupEq3, 0.24, 1.0, 260, 140);
      StartEqBar(LookupEq4, 0.36, 0.96, 340, 40);
      StartEqBar(LookupEq5, 0.30, 0.92, 400, 180);
    }
    else
    {
      LookupEq1.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      LookupEq2.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      LookupEq3.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      LookupEq4.BeginAnimation(ScaleTransform.ScaleYProperty, null);
      LookupEq5.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }
  }

  private static void StartEqBar(ScaleTransform target, double from, double to, int durationMs, int beginMs)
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

  private void OpenSource_Click(object sender, RoutedEventArgs e)
  {
    if (sender is not WpfButton { Tag: Uri url } || url.Scheme != Uri.UriSchemeHttps)
      return;

    try
    {
      Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }
    catch (System.ComponentModel.Win32Exception)
    {
      ActivityText.Text = LocalizationService.S("Lookup_SourceOpenFailed");
      ActivityText.Visibility = Visibility.Visible;
      VoiceActivityRow.Visibility = Visibility.Visible;
    }
  }

  private static double Clamp(double value, double min, double max, double fallback) =>
    double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

  private static WpfBrush ToBrush(string? value, WpfBrush fallback)
  {
    try
    {
      return value is null ? fallback : new WpfBrushConverter().ConvertFromInvariantString(value) as WpfBrush ?? fallback;
    }
    catch (FormatException)
    {
      return fallback;
    }
    catch (NotSupportedException)
    {
      return fallback;
    }
  }

  private void UpdateCurrencySwitchChips()
  {
    if (_answer.Currency is not { } ctx)
    {
      CurrencySwitchPanel.Visibility = Visibility.Collapsed;
      CurrencySwitchList.ItemsSource = null;
      return;
    }

    var codes = new List<string>(5);
    foreach (var code in QuickCurrencyCodes)
    {
      if (!string.Equals(code, ctx.OriginalAmount.Code, StringComparison.OrdinalIgnoreCase))
        codes.Add(code);
    }

    if (!codes.Contains(ctx.TargetCurrency, StringComparer.OrdinalIgnoreCase) &&
        !string.Equals(ctx.TargetCurrency, ctx.OriginalAmount.Code, StringComparison.OrdinalIgnoreCase))
    {
      codes.Insert(0, ctx.TargetCurrency);
    }

    if (codes.Count == 0)
    {
      CurrencySwitchPanel.Visibility = Visibility.Collapsed;
      CurrencySwitchList.ItemsSource = null;
      return;
    }

    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    var chips = codes.Select(code =>
    {
      var active = string.Equals(code, ctx.TargetCurrency, StringComparison.OrdinalIgnoreCase);
      var label = chinese ? $"{code} {LookupCurrency.GetName(code, true)}" : code;
      return new CurrencySwitchChip(
        code,
        label,
        active ? CurrencyActiveBg : CurrencyIdleBg,
        active ? CurrencyActiveFg : CurrencyIdleFg,
        !active && !_queryRunning);
    }).ToArray();

    CurrencySwitchList.ItemsSource = chips;
    CurrencySwitchPanel.Visibility = Visibility.Visible;
  }

  private void CurrencyChip_Click(object sender, RoutedEventArgs e)
  {
    if (sender is WpfButton { Tag: string code } && !_queryRunning)
      CurrencySwitchRequested?.Invoke(code);
  }

  private sealed record SelectionPreviewRow(LookupInput Input, BitmapSource? Thumbnail, string? Text);
  private sealed record CurrencySwitchChip(string Code, string Label, WpfBrush Background, WpfBrush Foreground, bool IsInteractive);
  private sealed record HistoryDisplayRow(LookupHistoryEntry Entry, string HeaderLabel, string SummaryPreview, string TimeLabel);
}
