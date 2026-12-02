using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Screen = System.Windows.Forms.Screen;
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
  private readonly double _configuredWidth;
  private WinRect _anchor;
  private IntPtr _hwnd;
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
    MouseEnter += (_, _) => Refresh();
    MouseLeave += (_, _) => Refresh();
    SizeChanged += (_, _) => Place();
    DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(Place));
    IsVisibleChanged += (_, _) => Refresh();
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
      Left = anchor.Left / dpi.DpiScaleX;
      Top = anchor.Top / dpi.DpiScaleY;
      Show();
    }

    UpdateLayout();
    Place();
  }

  internal void SetAnswer(LookupAnswer answer)
  {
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
    base.OnClosed(e);
  }

  private void Refresh()
  {
    var hasDetails = _answer.Details.Length > 0 || _answer.Sources is { Count: > 0 } || _answer.Summary.Length > 55;
    var showingDetails = hasDetails && _expanded;
    Summary.Text = _answer.Summary;
    Summary.MaxHeight = Summary.LineHeight * (showingDetails ? 5 : 2) + 1;
    SummaryButton.Cursor = hasDetails ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
    SummaryButton.ToolTip = hasDetails ? LocalizationService.S(showingDetails ? "Lookup_Collapse" : "Lookup_Expand") : null;
    AutomationProperties.SetName(SummaryButton, _answer.Summary);
    Chevron.Text = showingDetails ? "\uE70E" : "\uE70D";
    Chevron.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
    DetailsText.Text = _answer.Details;
    DetailsText.Visibility = _answer.Details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    if (!ReferenceEquals(SourceList.ItemsSource, _answer.Sources))
      SourceList.ItemsSource = _answer.Sources;
    DetailsPanel.Visibility = showingDetails ? Visibility.Visible : Visibility.Collapsed;

    Actions.Visibility = IsMouseOver || showingDetails || _voiceStatus is not null ? Visibility.Visible : Visibility.Collapsed;
    AddSelectionButton.IsEnabled = !_selecting && _voiceStatus is null;
    VoiceButton.IsEnabled = !_selecting && (_voiceStatus is null || _recording);
    VoiceGlyph.Text = _recording ? "\uE71A" : "\uE720";
    var voiceLabel = LocalizationService.S(_recording ? "Lookup_VoiceStop" : "Lookup_VoiceStart");
    VoiceButton.ToolTip = voiceLabel;
    AutomationProperties.SetName(VoiceButton, voiceLabel);
    ActivityText.Text = _voiceStatus ?? string.Empty;
    ActivityText.Visibility = _voiceStatus is null ? Visibility.Collapsed : Visibility.Visible;

    _dismissTimer.Stop();
    if (IsVisible && !IsMouseOver && !showingDetails && !_queryRunning && !_selecting && _voiceStatus is null)
      _dismissTimer.Start();
  }

  private void Place()
  {
    if (_hwnd == IntPtr.Zero || !IsVisible || ActualWidth < 1 || ActualHeight < 1)
      return;

    var work = Screen.FromRectangle(_anchor).WorkingArea;
    var dpi = ScreenMetricsService.GetDpiScale(this);
    var size = new WinSize(
      Math.Min(work.Width - 16, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX)),
      Math.Min(work.Height - 16, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY)));
    if (size.Width < 1 || size.Height < 1)
      return;

    var position = BubblePlacementService.Place(_anchor, size, work);
    NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, position.X, position.Y, 0, 0,
      NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOSIZE);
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
