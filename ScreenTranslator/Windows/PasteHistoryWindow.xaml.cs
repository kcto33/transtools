using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;

using Screen = System.Windows.Forms.Screen;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using DpiScale = System.Windows.DpiScale;

namespace ScreenTranslator.Windows;

public partial class PasteHistoryWindow : Window
{
  private const int PreviewMaxChars = 60;
  private const int ThumbnailDecodeWidth = 256;

  private static readonly WpfBrush PinnedBrush = CreateFrozenBrush(0xFF, 0x00, 0x67, 0xC0);
  private static readonly WpfBrush UnpinnedBrush = CreateFrozenBrush(0xFF, 0x64, 0x74, 0x8B);

  private readonly BubbleSettings _bubbleSettings;
  private readonly List<HistoryItem> _allItems = [];
  private DpiScale _dpi;
  private IntPtr _hwnd;
  private IntPtr _mouseHook;
  private NativeMethods.LowLevelMouseProc? _mouseHookProc;
  private Screen? _screen;
  private bool _searchInputEnabled;

  public event EventHandler<ClipboardHistoryEntry>? ItemActivated;
  public event EventHandler<ClipboardHistoryEntry>? ItemPinToggleRequested;
  public event EventHandler<ClipboardHistoryEntry>? ItemDeleteRequested;

  public PasteHistoryWindow(BubbleSettings? bubbleSettings = null)
  {
    InitializeComponent();

    _bubbleSettings = bubbleSettings ?? new BubbleSettings();
    ApplyBubbleStyle();
  }

  public int SelectedIndex => ItemsList.SelectedIndex;

  public string? SelectedText => (ItemsList.SelectedItem as HistoryItem)?.Entry.Text;

  public ClipboardHistoryEntry? SelectedEntry => (ItemsList.SelectedItem as HistoryItem)?.Entry;

  public bool IsSearchBoxFocused => SearchBox.IsKeyboardFocusWithin;

  public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchBox.Text);

  protected override void OnSourceInitialized(EventArgs e)
  {
    base.OnSourceInitialized(e);
    _dpi = VisualTreeHelper.GetDpi(this);

    _hwnd = new WindowInteropHelper(this).Handle;
    SetNoActivateStyle(enableNoActivate: true);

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
      .Select(s => ClipboardHistoryEntry.FromText(s))
      .ToArray();
    SetEntries(entries);
  }

  public void SetEntries(IReadOnlyList<ClipboardHistoryEntry> entries)
  {
    _allItems.Clear();
    foreach (var entry in entries)
    {
      if (entry.Kind == ClipboardHistoryEntryKind.Text && !string.IsNullOrWhiteSpace(entry.Text))
      {
        _allItems.Add(CreateHistoryItem(entry, BuildPreview(entry.Text), null, Visibility.Visible, Visibility.Collapsed));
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
        _allItems.Add(CreateHistoryItem(entry, label, thumb, Visibility.Collapsed, Visibility.Visible));
      }
    }

    ApplyFilter();
  }

  public void SetSearchQuery(string query)
  {
    SearchBox.Text = query ?? string.Empty;
  }

  public void ClearSearchQuery()
  {
    SearchBox.Text = string.Empty;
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

  private void ApplyFilter()
  {
    var query = SearchBox.Text;
    SearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
    ClearSearchButton.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

    var filtered = string.IsNullOrWhiteSpace(query)
      ? _allItems.ToList()
      : _allItems.Where(item => ClipboardHistoryService.MatchesFilter(item.Entry, query, item.Preview)).ToList();

    ItemsList.ItemsSource = filtered;
    ItemsList.SelectedIndex = filtered.Count > 0 ? 0 : -1;
    EmptySearchText.Visibility = filtered.Count == 0 && _allItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
  }

  private void SearchBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (IsDescendantOf<WpfButtonBase>(e.OriginalSource as DependencyObject))
      return;

    EnableSearchInput();
  }

  private void EnableSearchInput()
  {
    if (!_searchInputEnabled && _hwnd != IntPtr.Zero)
    {
      _searchInputEnabled = true;
      SetNoActivateStyle(enableNoActivate: false);
    }

    Activate();
    SearchBox.Focus();
    SearchBox.CaretIndex = SearchBox.Text.Length;
  }

  private void SetNoActivateStyle(bool enableNoActivate)
  {
    if (_hwnd == IntPtr.Zero)
      return;

    var ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
    ex |= NativeMethods.WS_EX_TOOLWINDOW;
    if (enableNoActivate)
      ex |= NativeMethods.WS_EX_NOACTIVATE;
    else
      ex &= ~NativeMethods.WS_EX_NOACTIVATE;

    NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, ex);
  }

  private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
  {
    ApplyFilter();
  }

  private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
  {
    if (e.Key == Key.Down)
    {
      MoveSelection(1);
      e.Handled = true;
    }
    else if (e.Key == Key.Up)
    {
      MoveSelection(-1);
      e.Handled = true;
    }
    else if (e.Key == Key.Enter)
    {
      if (SelectedEntry is { } entry)
        ItemActivated?.Invoke(this, entry);
      e.Handled = true;
    }
    else if (e.Key == Key.Escape)
    {
      if (HasSearchQuery)
        ClearSearchQuery();
      else
        Close();
      e.Handled = true;
    }
  }

  private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
  {
    ClearSearchQuery();
  }

  private void PinItemButton_Click(object sender, RoutedEventArgs e)
  {
    if (sender is WpfButton { Tag: ClipboardHistoryEntry entry })
      ItemPinToggleRequested?.Invoke(this, entry);
  }

  private void DeleteItemButton_Click(object sender, RoutedEventArgs e)
  {
    if (sender is WpfButton { Tag: ClipboardHistoryEntry entry })
      ItemDeleteRequested?.Invoke(this, entry);
  }

  private void ItemsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
  {
    if (IsDescendantOf<WpfButtonBase>(e.OriginalSource as DependencyObject))
      return;

    var dep = e.OriginalSource as DependencyObject;
    while (dep is not null && dep is not ListBoxItem)
      dep = VisualTreeHelper.GetParent(dep);

    if (dep is ListBoxItem { DataContext: HistoryItem item })
    {
      ItemsList.SelectedItem = item;
      ItemActivated?.Invoke(this, item.Entry);
    }
  }

  private static HistoryItem CreateHistoryItem(
    ClipboardHistoryEntry entry,
    string preview,
    BitmapSource? thumbnail,
    Visibility textVisibility,
    Visibility imageVisibility)
  {
    var pinTooltip = entry.IsPinned
      ? LocalizationService.GetString("PasteHistory_UnpinItem", "Unpin")
      : LocalizationService.GetString("PasteHistory_PinItem", "Pin to top");
    return new HistoryItem(
      entry,
      preview,
      thumbnail,
      textVisibility,
      imageVisibility,
      entry.IsPinned ? PinnedBrush : UnpinnedBrush,
      entry.IsPinned ? 1.0 : 0.52,
      pinTooltip);
  }

  private static bool IsDescendantOf<T>(DependencyObject? node) where T : DependencyObject
  {
    while (node is not null)
    {
      if (node is T)
        return true;

      node = node is Visual or System.Windows.Media.Media3D.Visual3D
        ? VisualTreeHelper.GetParent(node)
        : LogicalTreeHelper.GetParent(node);
    }

    return false;
  }

  private static WpfBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
  {
    var brush = new SolidColorBrush(WpfColor.FromArgb(a, r, g, b));
    brush.Freeze();
    return brush;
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
      var textBrush = new SolidColorBrush(textColor);
      ItemsList.Foreground = textBrush;
      SearchBox.Foreground = textBrush;
      SearchBox.CaretBrush = textBrush;
      SearchPlaceholder.Foreground = textBrush;
      EmptySearchText.Foreground = textBrush;
      ItemsList.FontFamily = BubbleSkinService.CreateFontFamily(_bubbleSettings.FontFamily);
      ItemsList.FontSize = _bubbleSettings.FontSize;

      if (_screen is not null)
      {
        var maxWidth = Math.Max(260, (int)(_screen.WorkingArea.Width * _bubbleSettings.MaxWidthRatio));
        var contentMaxWidth = maxWidth - _bubbleSettings.Padding * 2 - 2;
        ItemsList.MaxWidth = contentMaxWidth;
        SearchBorder.MaxWidth = contentMaxWidth;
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
    if (nCode >= 0 && IsVisible && _hwnd != IntPtr.Zero)
    {
      var msg = wParam.ToInt32();
      if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN)
      {
        var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        if (NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
          var inside = info.pt.X >= rect.Left && info.pt.X <= rect.Right &&
                       info.pt.Y >= rect.Top && info.pt.Y <= rect.Bottom;
          if (!inside)
          {
            Dispatcher.BeginInvoke(Close);
          }
        }
      }
    }

    return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
  }

  private sealed record HistoryItem(
    ClipboardHistoryEntry Entry,
    string Preview,
    BitmapSource? Thumbnail,
    Visibility TextVisibility,
    Visibility ImageVisibility,
    WpfBrush PinForeground,
    double PinOpacity,
    string PinTooltip);
}
