using System.Security.Cryptography;
using System.Windows.Interop;

using ScreenTranslator.Interop;
using ScreenTranslator.Models;

using WpfApplication = System.Windows.Application;

namespace ScreenTranslator.Services;

public sealed class ClipboardHistoryService : IDisposable
{
  private const int MaxTextLength = 100_000;
  internal const int DefaultMaxSingleImageBytes = 16 * 1024 * 1024;
  internal const long DefaultMaxTotalImageBytes = 64L * 1024 * 1024;

  private readonly object _lock = new();
  private readonly List<ClipboardHistoryEntry> _recent = new();
  private readonly int _maxSingleImageBytes;
  private readonly long _maxTotalImageBytes;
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

  internal ClipboardHistoryService(
    int maxItems,
    bool enableListener,
    int maxSingleImageBytes = DefaultMaxSingleImageBytes,
    long maxTotalImageBytes = DefaultMaxTotalImageBytes)
  {
    _maxItems = Math.Clamp(maxItems, 1, 20);
    _maxSingleImageBytes = Math.Max(1, maxSingleImageBytes);
    _maxTotalImageBytes = Math.Max(1, maxTotalImageBytes);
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
      EnforceLimitsLocked();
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

  public bool TogglePin(ClipboardHistoryEntry entry)
  {
    ArgumentNullException.ThrowIfNull(entry);
    var changed = false;
    lock (_lock)
    {
      var index = FindEntryIndexLocked(entry);
      if (index < 0)
        return false;

      var existing = _recent[index];
      var updated = existing with { IsPinned = !existing.IsPinned };
      _recent.RemoveAt(index);

      if (updated.IsPinned)
      {
        _recent.Insert(0, updated);
      }
      else
      {
        var insertIndex = FindFirstUnpinnedIndexLocked();
        _recent.Insert(insertIndex, updated);
      }

      EnforceLimitsLocked();
      changed = true;
    }

    if (changed)
      HistoryChanged?.Invoke(this, EventArgs.Empty);

    return changed;
  }

  public bool RemoveEntry(ClipboardHistoryEntry entry)
  {
    ArgumentNullException.ThrowIfNull(entry);
    var changed = false;
    lock (_lock)
    {
      var index = FindEntryIndexLocked(entry);
      if (index < 0)
        return false;

      _recent.RemoveAt(index);
      changed = true;
    }

    if (changed)
      HistoryChanged?.Invoke(this, EventArgs.Empty);

    return changed;
  }

  internal static bool MatchesFilter(ClipboardHistoryEntry entry, string? query, string? imageDisplayLabel = null)
  {
    if (string.IsNullOrWhiteSpace(query))
      return true;

    var trimmed = query.Trim();
    if (entry.Kind == ClipboardHistoryEntryKind.Text)
      return !string.IsNullOrEmpty(entry.Text) && entry.Text.Contains(trimmed, StringComparison.OrdinalIgnoreCase);

    if (entry.Kind == ClipboardHistoryEntryKind.Image)
    {
      if (!string.IsNullOrEmpty(imageDisplayLabel) &&
          imageDisplayLabel.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }

      var sizeToken = $"{entry.ImageWidth}x{entry.ImageHeight}";
      var unicodeSizeToken = $"{entry.ImageWidth}×{entry.ImageHeight}";
      return sizeToken.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
             unicodeSizeToken.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
             "image".Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
             "图片".Contains(trimmed, StringComparison.OrdinalIgnoreCase);
    }

    return false;
  }

  internal long GetTotalImageBytes()
  {
    lock (_lock)
    {
      return GetTotalImageBytesLocked();
    }
  }

  internal void AddTextEntry(string text)
  {
    if (string.IsNullOrWhiteSpace(text))
      return;

    if (text.Length > MaxTextLength)
      text = text[..MaxTextLength];

    var changed = false;
    lock (_lock)
    {
      var existingIndex = _recent.FindIndex(e =>
        e.Kind == ClipboardHistoryEntryKind.Text &&
        string.Equals(e.Text, text, StringComparison.Ordinal));
      var wasPinned = existingIndex >= 0 && _recent[existingIndex].IsPinned;
      if (wasPinned && existingIndex == 0)
        return;

      var firstUnpinned = FindFirstUnpinnedIndexLocked();
      if (!wasPinned && existingIndex == firstUnpinned && existingIndex >= 0)
        return;

      if (existingIndex >= 0)
        _recent.RemoveAt(existingIndex);

      var entry = ClipboardHistoryEntry.FromText(text, isPinned: wasPinned);
      if (wasPinned)
        _recent.Insert(0, entry);
      else
        _recent.Insert(FindFirstUnpinnedIndexLocked(), entry);

      EnforceLimitsLocked();
      changed = true;
    }

    if (changed)
      HistoryChanged?.Invoke(this, EventArgs.Empty);
  }

  internal void AddImageEntry(byte[] pngBytes, int width, int height)
  {
    if (pngBytes is null || pngBytes.Length == 0 || width <= 0 || height <= 0)
      return;

    if (pngBytes.Length > _maxSingleImageBytes || pngBytes.Length > _maxTotalImageBytes)
      return;

    var hash = ComputeImageHash(pngBytes);
    var changed = false;
    lock (_lock)
    {
      var existingIndex = _recent.FindIndex(e =>
        e.Kind == ClipboardHistoryEntryKind.Image &&
        string.Equals(e.ImageHash, hash, StringComparison.Ordinal));
      var wasPinned = existingIndex >= 0 && _recent[existingIndex].IsPinned;
      if (wasPinned && existingIndex == 0)
        return;

      var firstUnpinned = FindFirstUnpinnedIndexLocked();
      if (!wasPinned && existingIndex == firstUnpinned && existingIndex >= 0)
        return;

      if (existingIndex >= 0)
        _recent.RemoveAt(existingIndex);

      var entry = ClipboardHistoryEntry.FromImage(pngBytes, hash, width, height, isPinned: wasPinned);
      if (wasPinned)
        _recent.Insert(0, entry);
      else
        _recent.Insert(FindFirstUnpinnedIndexLocked(), entry);

      EnforceLimitsLocked();
      changed = true;
    }

    if (changed)
      HistoryChanged?.Invoke(this, EventArgs.Empty);
  }

  private int FindEntryIndexLocked(ClipboardHistoryEntry target)
  {
    for (var i = 0; i < _recent.Count; i++)
    {
      var candidate = _recent[i];
      if (candidate.Kind != target.Kind)
        continue;

      if (candidate.Kind == ClipboardHistoryEntryKind.Text &&
          string.Equals(candidate.Text, target.Text, StringComparison.Ordinal))
      {
        return i;
      }

      if (candidate.Kind == ClipboardHistoryEntryKind.Image &&
          string.Equals(candidate.ImageHash, target.ImageHash, StringComparison.Ordinal))
      {
        return i;
      }
    }

    return -1;
  }

  private int FindFirstUnpinnedIndexLocked()
  {
    for (var i = 0; i < _recent.Count; i++)
    {
      if (!_recent[i].IsPinned)
        return i;
    }

    return _recent.Count;
  }

  private long GetTotalImageBytesLocked()
  {
    long total = 0;
    foreach (var item in _recent)
    {
      if (item.Kind == ClipboardHistoryEntryKind.Image && item.ImagePngBytes is { Length: > 0 } bytes)
        total += bytes.Length;
    }

    return total;
  }

  private void EnforceLimitsLocked()
  {
    // 1. Keep pinned items protected first; trim oldest unpinned entries beyond _maxItems.
    while (_recent.Count > _maxItems)
    {
      var removeIndex = _recent.FindLastIndex(e => !e.IsPinned);
      if (removeIndex < 0)
        removeIndex = _recent.Count - 1;

      _recent.RemoveAt(removeIndex);
    }

    // 2. Enforce total image memory budget, evicting oldest unpinned images first.
    while (GetTotalImageBytesLocked() > _maxTotalImageBytes)
    {
      var removeIndex = _recent.FindLastIndex(e => !e.IsPinned && e.Kind == ClipboardHistoryEntryKind.Image);
      if (removeIndex < 0)
        removeIndex = _recent.FindLastIndex(e => e.Kind == ClipboardHistoryEntryKind.Image);

      if (removeIndex < 0)
        break;

      _recent.RemoveAt(removeIndex);
    }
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
