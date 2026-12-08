using System.Security.Cryptography;
using System.Windows.Interop;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;

using WpfApplication = System.Windows.Application;

namespace ScreenTranslator.Services;

public sealed class ClipboardHistoryService : IDisposable
{
  private const int MaxTextLength = 100_000;

  private readonly object _lock = new();
  private readonly List<ClipboardHistoryEntry> _recent = new();
  private int _maxItems;
  private HwndSource? _source;
  private volatile string? _suppressTextOnce;
  private volatile string? _suppressImageHashOnce;
  private int _suppressTrackingDepth;
  private bool _disposed;

  public event EventHandler? HistoryChanged;

  public ClipboardHistoryService(int maxItems = 3)
    : this(maxItems, enableListener: true)
  {
  }

  internal ClipboardHistoryService(int maxItems, bool enableListener)
  {
    _maxItems = Math.Clamp(maxItems, 1, 20);
    if (enableListener)
      InitializeListenerWindow();
  }

  /// <summary>
  /// 更新最大历史条目数，立即生效
  /// </summary>
  public void UpdateMaxItems(int maxItems)
  {
    var newMax = Math.Clamp(maxItems, 1, 20);
    lock (_lock)
    {
      _maxItems = newMax;
      if (_recent.Count > _maxItems)
      {
        _recent.RemoveRange(_maxItems, _recent.Count - _maxItems);
      }
    }
  }

  public IReadOnlyList<string> GetRecent()
  {
    lock (_lock)
    {
      return _recent
        .Where(e => e.Kind == ClipboardHistoryEntryKind.Text && !string.IsNullOrEmpty(e.Text))
        .Select(e => e.Text!)
        .ToArray();
    }
  }

  public IReadOnlyList<ClipboardHistoryEntry> GetRecentEntries()
  {
    lock (_lock)
    {
      return _recent.ToArray();
    }
  }

  public async Task SetClipboardTextAsync(string text, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();

    text ??= string.Empty;
    if (text.Length > MaxTextLength)
      text = text[..MaxTextLength];

    Interlocked.Exchange(ref _suppressTextOnce, text);
    await ClipboardThread.TrySetTextAsync(text, ct);
  }

  public async Task SetClipboardEntryAsync(ClipboardHistoryEntry entry, CancellationToken ct = default)
  {
    ArgumentNullException.ThrowIfNull(entry);
    ct.ThrowIfCancellationRequested();

    if (entry.Kind == ClipboardHistoryEntryKind.Text && !string.IsNullOrEmpty(entry.Text))
    {
      await SetClipboardTextAsync(entry.Text, ct);
      return;
    }

    if (entry.Kind == ClipboardHistoryEntryKind.Image && entry.ImagePngBytes is { Length: > 0 })
    {
      var hash = entry.ImageHash ?? ComputeImageHash(entry.ImagePngBytes);
      Interlocked.Exchange(ref _suppressImageHashOnce, hash);
      await ClipboardThread.TrySetImagePngAsync(entry.ImagePngBytes, ct);
    }
  }

  public IDisposable SuppressTracking()
  {
    Interlocked.Increment(ref _suppressTrackingDepth);
    return new TrackingSuppressionScope(this);
  }

  public void Dispose()
  {
    if (_disposed)
      return;
    _disposed = true;

    if (_source is not null)
    {
      try { NativeMethods.RemoveClipboardFormatListener(_source.Handle); } catch { }
      try { _source.RemoveHook(WndProc); } catch { }
      try { _source.Dispose(); } catch { }
      _source = null;
    }
  }

  internal void AddTextEntry(string text)
  {
    if (string.IsNullOrWhiteSpace(text))
      return;

    if (text.Length > MaxTextLength)
      text = text[..MaxTextLength];

    var entry = ClipboardHistoryEntry.FromText(text);
    var changed = false;
    lock (_lock)
    {
      if (_recent.Count > 0 &&
          _recent[0].Kind == ClipboardHistoryEntryKind.Text &&
          string.Equals(_recent[0].Text, text, StringComparison.Ordinal))
      {
        return;
      }

      _recent.RemoveAll(e => e.Kind == ClipboardHistoryEntryKind.Text &&
                             string.Equals(e.Text, text, StringComparison.Ordinal));
      _recent.Insert(0, entry);
      if (_recent.Count > _maxItems)
        _recent.RemoveRange(_maxItems, _recent.Count - _maxItems);

      changed = true;
    }

    if (changed)
      HistoryChanged?.Invoke(this, EventArgs.Empty);
  }

  internal void AddImageEntry(byte[] pngBytes, int width, int height)
  {
    if (pngBytes is null || pngBytes.Length == 0 || width <= 0 || height <= 0)
      return;

    var hash = ComputeImageHash(pngBytes);
    var entry = ClipboardHistoryEntry.FromImage(pngBytes, hash, width, height);
    var changed = false;
    lock (_lock)
    {
      if (_recent.Count > 0 &&
          _recent[0].Kind == ClipboardHistoryEntryKind.Image &&
          string.Equals(_recent[0].ImageHash, hash, StringComparison.Ordinal))
      {
        return;
      }

      _recent.RemoveAll(e => e.Kind == ClipboardHistoryEntryKind.Image &&
                             string.Equals(e.ImageHash, hash, StringComparison.Ordinal));
      _recent.Insert(0, entry);
      if (_recent.Count > _maxItems)
        _recent.RemoveRange(_maxItems, _recent.Count - _maxItems);

      changed = true;
    }

    if (changed)
      HistoryChanged?.Invoke(this, EventArgs.Empty);
  }

  internal static string ComputeImageHash(byte[] bytes) =>
    Convert.ToHexString(SHA256.HashData(bytes));

  private void InitializeListenerWindow()
  {
    var p = new HwndSourceParameters("ScreenTranslator.ClipboardListener")
    {
      Width = 0,
      Height = 0,
      ParentWindow = NativeMethods.HWND_MESSAGE,
      WindowStyle = 0,
    };

    _source = new HwndSource(p);
    _source.AddHook(WndProc);

    NativeMethods.AddClipboardFormatListener(_source.Handle);
  }

  private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
  {
    if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
    {
      handled = true;

      _ = WpfApplication.Current.Dispatcher.BeginInvoke(async () =>
      {
        if (_disposed || Volatile.Read(ref _suppressTrackingDepth) > 0)
          return;

        var text = await ClipboardThread.TryGetTextAsync();
        if (!string.IsNullOrWhiteSpace(text))
        {
          if (text.Length > MaxTextLength)
            text = text[..MaxTextLength];

          if (Volatile.Read(ref _suppressTrackingDepth) > 0)
            return;

          var suppress = Interlocked.Exchange(ref _suppressTextOnce, null);
          if (suppress is not null && string.Equals(text, suppress, StringComparison.Ordinal))
            return;

          AddTextEntry(text);
          return;
        }

        var image = await ClipboardThread.TryGetImagePngAsync();
        if (image is null || Volatile.Read(ref _suppressTrackingDepth) > 0)
          return;

        var hash = ComputeImageHash(image.Value.PngBytes);
        var suppressImage = Interlocked.Exchange(ref _suppressImageHashOnce, null);
        if (suppressImage is not null && string.Equals(hash, suppressImage, StringComparison.Ordinal))
          return;

        AddImageEntry(image.Value.PngBytes, image.Value.Width, image.Value.Height);
      });
    }

    return IntPtr.Zero;
  }

  private void ReleaseTrackingSuppression()
  {
    if (Interlocked.Decrement(ref _suppressTrackingDepth) < 0)
      Interlocked.Exchange(ref _suppressTrackingDepth, 0);
  }

  private sealed class TrackingSuppressionScope : IDisposable
  {
    private ClipboardHistoryService? _owner;

    public TrackingSuppressionScope(ClipboardHistoryService owner)
    {
      _owner = owner;
    }

    public void Dispose()
    {
      Interlocked.Exchange(ref _owner, null)?.ReleaseTrackingSuppression();
    }
  }
}
