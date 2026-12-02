using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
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
using WpfTextElement = System.Windows.Documents.TextElement;

namespace ScreenTranslator.Windows;

public sealed partial class LookupBubbleWindow : Window
{
  private readonly DispatcherTimer _dismissTimer;
  private readonly DispatcherTimer _hoverLeaveTimer;
  private readonly double _configuredWidth;
  private WinRect _anchor;
  private WinPoint _placedPos;
  private IntPtr _hwnd;
  private bool _placed;
  private bool _placing;
  private bool _hoverVisible;
  private bool _expanded;
  private bool _queryRunning;
  private bool _selecting;
  private bool _recording;
  private string? _voiceStatus;
  private LookupAnswer _answer = new("…");

  internal event EventHandler? AddSelectionRequested;
  internal event EventHandler? VoiceRequested;

  internal LookupBubbleWindow(LookupSettings settings, BubbleSettings? appearance)
  {
    InitializeComponent();
    appearance ??= new BubbleSettings();
    _configuredWidth = Clamp(settings.MaxWidth, 200, 640, 350);
    Chrome.Padding = new Thickness(Clamp(settings.Padding, 4, 24, 10));
    Chrome.CornerRadius = new CornerRadius(Clamp(appearance.CornerRadius, 0, 24, 8));
    Chrome.Background = ToBrush(appearance.BackgroundColor, Chrome.Background);
    Chrome.BorderBrush = ToBrush(appearance.BorderColor, Chrome.BorderBrush);
    Chrome.SetValue(WpfTextElement.ForegroundProperty, ToBrush(appearance.TextColor, Summary.Foreground));
    if (!string.IsNullOrWhiteSpace(appearance.FontFamily))
      Chrome.SetValue(WpfTextElement.FontFamilyProperty, new System.Windows.Media.FontFamily(appearance.FontFamily));
    Summary.FontSize = Clamp(settings.FontSize, 11, 24, 14);
    Summary.LineHeight = Math.Ceiling(Summary.FontSize * 1.42);
    Summary.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

    _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
    _dismissTimer.Tick += (_, _) => Close();
    _hoverLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
    _hoverLeaveTimer.Tick += OnHoverLeaveTimerTick;
    MouseEnter += OnBubbleMouseEnter;
    MouseLeave += OnBubbleMouseLeave;
    SizeChanged += (_, _) => Place(reanchor: false);
    DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(() => Place(reanchor: false)));
    IsVisibleChanged += (_, _) =>
    {
      if (!_placing)
        Refresh();
    };
    Refresh();
  }

  internal void ShowAt(WinRect anchor)
  {
    _anchor = anchor;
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

  internal void SetVoiceActivity(string? statusKey, bool recording = false)
  {
    _voiceStatus = statusKey is null ? null : LocalizationService.S(statusKey);
    _recording = recording;
    Refresh();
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
    _dismissTimer.Stop();
    _hoverLeaveTimer.Stop();
    base.OnClosed(e);
  }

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
    var hasDetails = _answer.Details.Length > 0 || _answer.Sources is { Count: > 0 } || _answer.Summary.Length > 55;
    var showingDetails = hasDetails && _expanded;
    if (Summary.Text != _answer.Summary)
      Summary.Text = _answer.Summary;
    Summary.MaxHeight = Summary.LineHeight * (showingDetails ? 5 : 2) + 1;
    SummaryButton.Cursor = hasDetails ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
    SummaryButton.ToolTip = hasDetails ? LocalizationService.S(showingDetails ? "Lookup_Collapse" : "Lookup_Expand") : null;
    AutomationProperties.SetName(SummaryButton, _answer.Summary);
    Chevron.Text = showingDetails ? "\uE70E" : "\uE70D";
    Chevron.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
    if (DetailsText.Text != _answer.Details)
      DetailsText.Text = _answer.Details;
    DetailsText.Visibility = _answer.Details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    if (!ReferenceEquals(SourceList.ItemsSource, _answer.Sources))
      SourceList.ItemsSource = _answer.Sources;
    DetailsPanel.Visibility = showingDetails ? Visibility.Visible : Visibility.Collapsed;

    Actions.Visibility = _hoverVisible || showingDetails || _voiceStatus is not null ? Visibility.Visible : Visibility.Collapsed;
    AddSelectionButton.IsEnabled = !_selecting && _voiceStatus is null;
    VoiceButton.IsEnabled = !_selecting && (_voiceStatus is null || _recording);
    VoiceGlyph.Text = _recording ? "\uE71A" : "\uE720";
    var voiceLabel = LocalizationService.S(_recording ? "Lookup_VoiceStop" : "Lookup_VoiceStart");
    VoiceButton.ToolTip = voiceLabel;
    AutomationProperties.SetName(VoiceButton, voiceLabel);
    var activity = _voiceStatus ?? string.Empty;
    if (ActivityText.Text != activity)
      ActivityText.Text = activity;
    ActivityText.Visibility = _voiceStatus is null ? Visibility.Collapsed : Visibility.Visible;

    _dismissTimer.Stop();
    if (IsVisible && !_hoverVisible && !showingDetails && !_queryRunning && !_selecting && _voiceStatus is null)
      _dismissTimer.Start();
  }

  private void Place(bool reanchor)
  {
    if (_placing || _hwnd == IntPtr.Zero || !IsVisible || ActualWidth < 1 || ActualHeight < 1)
      return;

    var work = Screen.FromRectangle(_anchor).WorkingArea;
    var hasRect = NativeMethods.GetWindowRect(_hwnd, out var currentRect);
    var dpi = ScreenMetricsService.GetDpiScale(this);
    // SizeChanged sees the new WPF size before SizeToContent updates the native window.
    var widthPx = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
    var heightPx = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
    var size = new WinSize(Math.Min(work.Width - 16, widthPx), Math.Min(work.Height - 16, heightPx));
    if (size.Width < 1 || size.Height < 1)
      return;

    var keepAnchor = !reanchor && _placed && (_hoverVisible || _expanded || _voiceStatus is not null);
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
    if (a.Summary != b.Summary || a.Details != b.Details || a.CurrencyConverted != b.CurrencyConverted)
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

  private void ToggleDetails_Click(object sender, RoutedEventArgs e)
  {
    if (Chevron.Visibility != Visibility.Visible)
      return;

    _expanded = !_expanded;
    Refresh();
  }

  private void AddSelection_Click(object sender, RoutedEventArgs e) => AddSelectionRequested?.Invoke(this, EventArgs.Empty);

  private void Voice_Click(object sender, RoutedEventArgs e) => VoiceRequested?.Invoke(this, EventArgs.Empty);

  private void Close_Click(object sender, RoutedEventArgs e) => Close();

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
}
