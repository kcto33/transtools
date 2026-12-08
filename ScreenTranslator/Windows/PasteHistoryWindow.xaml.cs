using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;

using Screen = System.Windows.Forms.Screen;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using DpiScale = System.Windows.DpiScale;

namespace ScreenTranslator.Windows;

public partial class PasteHistoryWindow : Window
{
  private const int PreviewMaxChars = 60;
  private const int ThumbnailDecodeWidth = 256;

  private readonly BubbleSettings _bubbleSettings;
  private DpiScale _dpi;
  private IntPtr _hwnd;
  private IntPtr _mouseHook;
  private NativeMethods.LowLevelMouseProc? _mouseHookProc;
  private Screen? _screen;

  public event EventHandler<ClipboardHistoryEntry>? ItemActivated;

  public PasteHistoryWindow(BubbleSettings? bubbleSettings = null)
  {
    InitializeComponent();

    _bubbleSettings = bubbleSettings ?? new BubbleSettings();
    ApplyBubbleStyle();
  }

  public int SelectedIndex => ItemsList.SelectedIndex;

  public string? SelectedText => (ItemsList.SelectedItem as HistoryItem)?.Entry.Text;

  public ClipboardHistoryEntry? SelectedEntry => (ItemsList.SelectedItem as HistoryItem)?.Entry;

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

  protected override void OnClosed(EventArgs e)
  {
    RemoveMouseHook();
    base.OnClosed(e);
  }

  public void SetItems(IReadOnlyList<string> items)
  {
    var entries = items
      .Where(s => !string.IsNullOrWhiteSpace(s))
      .Select(ClipboardHistoryEntry.FromText)
      .ToArray();
    SetEntries(entries);
  }

  public void SetEntries(IReadOnlyList<ClipboardHistoryEntry> entries)
  {
    var list = new List<HistoryItem>(entries.Count);
    foreach (var entry in entries)
    {
      if (entry.Kind == ClipboardHistoryEntryKind.Text && !string.IsNullOrWhiteSpace(entry.Text))
      {
        list.Add(new HistoryItem(entry, BuildPreview(entry.Text), null, Visibility.Visible, Visibility.Collapsed));
      }
      else if (entry.Kind == ClipboardHistoryEntryKind.Image && entry.ImagePngBytes is { Length: > 0 })
      {
        var thumb = DecodeThumbnail(entry.ImagePngBytes);
        if (thumb is null)
          continue;

        var label = string.Format(
          LocalizationService.GetString("PasteHistory_ImageLabel", "Image {0} × {1}"),
          entry.ImageWidth,
          entry.ImageHeight);
        list.Add(new HistoryItem(entry, label, thumb, Visibility.Collapsed, Visibility.Visible));
      }
    }

    ItemsList.ItemsSource = list;
    ItemsList.SelectedIndex = list.Count > 0 ? 0 : -1;
  }

  public void MoveSelection(int delta)
  {
    var count = ItemsList.Items.Count;
    if (count <= 0)
      return;

    var idx = ItemsList.SelectedIndex;
    if (idx < 0)
      idx = 0;

    idx = (idx + delta) % count;
    if (idx < 0)
      idx += count;

    ItemsList.SelectedIndex = idx;
    ItemsList.ScrollIntoView(ItemsList.SelectedItem);
  }

  public void ShowAtCursor()
  {
    if (!NativeMethods.GetCursorPos(out var p))
      return;

    _screen = Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));

    ApplyBubbleStyle();

    if (!IsVisible)
      Show();

    UpdateLayout();
    PlaceNear(p);
  }

  private void ItemsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
  {
    var dep = e.OriginalSource as DependencyObject;
    while (dep is not null && dep is not ListBoxItem)
      dep = VisualTreeHelper.GetParent(dep);

    if (dep is ListBoxItem { DataContext: HistoryItem item })
    {
      ItemsList.SelectedItem = item;
      ItemActivated?.Invoke(this, item.Entry);
    }
  }

  private static BitmapSource? DecodeThumbnail(byte[] pngBytes)
  {
    try
    {
      var bmp = new BitmapImage();
      using var stream = new MemoryStream(pngBytes, writable: false);
      bmp.BeginInit();
      bmp.CacheOption = BitmapCacheOption.OnLoad;
      bmp.DecodePixelWidth = ThumbnailDecodeWidth;
      bmp.StreamSource = stream;
      bmp.EndInit();
      bmp.Freeze();
      return bmp;
    }
    catch
    {
      return null;
    }
  }

  private void PlaceNear(NativeMethods.POINT cursorPx)
  {
    if (_screen is null)
      return;

    var work = _screen.WorkingArea;

    var windowWidthPx = (int)Math.Ceiling(ActualWidth * _dpi.DpiScaleX);
    var windowHeightPx = (int)Math.Ceiling(ActualHeight * _dpi.DpiScaleY);

    var x = cursorPx.X + 12;
    var y = cursorPx.Y + 12;

    if (x + windowWidthPx > work.Right)
      x = work.Right - windowWidthPx;
    if (y + windowHeightPx > work.Bottom)
      y = work.Bottom - windowHeightPx;

    if (x < work.Left)
      x = work.Left;
    if (y < work.Top)
      y = work.Top;

    NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, windowWidthPx, windowHeightPx,
      NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
  }

  private void ApplyBubbleStyle()
  {
    try
    {
      Chrome.Background = BubbleSkinService.CreateBackground(_bubbleSettings);

      var borderColor = (WpfColor)WpfColorConverter.ConvertFromString(_bubbleSettings.BorderColor);
      Chrome.BorderBrush = new SolidColorBrush(borderColor);

      Chrome.CornerRadius = new CornerRadius(_bubbleSettings.CornerRadius);
      Chrome.Padding = new Thickness(_bubbleSettings.Padding);

      var textColor = (WpfColor)WpfColorConverter.ConvertFromString(_bubbleSettings.TextColor);
      ItemsList.Foreground = new SolidColorBrush(textColor);
      ItemsList.FontFamily = BubbleSkinService.CreateFontFamily(_bubbleSettings.FontFamily);
      ItemsList.FontSize = _bubbleSettings.FontSize;

      if (_screen is not null)
      {
        var maxWidth = Math.Max(220, (int)(_screen.WorkingArea.Width * _bubbleSettings.MaxWidthRatio));
        ItemsList.MaxWidth = maxWidth - _bubbleSettings.Padding * 2 - 2;
      }
    }
    catch
    {
      // ignore and fall back to defaults
    }
  }

  private static string BuildPreview(string text)
  {
    var normalized = text
      .Replace("\r\n", " ")
      .Replace("\n", " ")
      .Replace("\r", " ");

    normalized = string.Join(' ', normalized
      .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    if (normalized.Length <= PreviewMaxChars)
      return normalized;

    return normalized[..(PreviewMaxChars - 3)] + "...";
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

  private IntPtr LowLevelMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
  {
    if (nCode >= 0 && IsVisible)
    {
      var msg = wParam.ToInt32();
      if (msg == NativeMethods.WM_LBUTTONDOWN || msg == NativeMethods.WM_RBUTTONDOWN)
      {
        var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        if (!IsPointInsideWindow(data.pt))
        {
          Dispatcher.BeginInvoke(() =>
          {
            if (IsVisible)
              Close();
          });
        }
      }
    }

    return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
  }

  private bool IsPointInsideWindow(NativeMethods.POINT pt)
  {
    if (_hwnd == IntPtr.Zero)
      return false;

    if (!NativeMethods.GetWindowRect(_hwnd, out var r))
      return false;

    return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
  }

  private sealed record HistoryItem(
    ClipboardHistoryEntry Entry,
    string Preview,
    BitmapSource? Thumbnail,
    Visibility TextVisibility,
    Visibility ImageVisibility);
}
