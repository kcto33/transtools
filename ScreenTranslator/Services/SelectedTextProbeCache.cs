namespace ScreenTranslator.Services;

internal sealed class SelectedTextProbeCache
{
  private sealed record Snapshot(IntPtr Window, long Revision, long ReadAt, string Text);
  private sealed record PendingRead(IntPtr Window, long Revision, Task<string?> Task);

  private readonly object _gate = new();
  private readonly Func<IntPtr> _getForegroundWindow;
  private readonly Func<IntPtr, CancellationToken, Task<string?>> _readSelectionAsync;
  private readonly Func<long> _getTickCount;
  private readonly CancellationToken _lifetime;
  private readonly int _maxAgeMs;
  private Snapshot? _snapshot;
  private PendingRead? _pending;
  private long _revision;

  internal SelectedTextProbeCache(
    Func<IntPtr> getForegroundWindow,
    Func<IntPtr, CancellationToken, Task<string?>> readSelectionAsync,
    CancellationToken lifetime,
    Func<long>? getTickCount = null,
    int maxAgeMs = 500)
  {
    _getForegroundWindow = getForegroundWindow;
    _readSelectionAsync = readSelectionAsync;
    _lifetime = lifetime;
    _getTickCount = getTickCount ?? (() => Environment.TickCount64);
    _maxAgeMs = maxAgeMs;
  }

  internal void Invalidate()
  {
    lock (_gate)
    {
      _revision++;
      _snapshot = null;
      _pending = null;
    }
  }

  internal Task<string?> ReadAsync(IntPtr window, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    lock (_gate)
    {
      if (_lifetime.IsCancellationRequested || window == IntPtr.Zero || window != _getForegroundWindow())
        return Task.FromResult<string?>(null);

      if (TryGetSelection(window, out var text))
        return Task.FromResult(text);

      return GetOrStartRead(window).WaitAsync(ct);
    }
  }

  internal Task RefreshAsync()
  {
    lock (_gate)
    {
      var window = _getForegroundWindow();
      if (_lifetime.IsCancellationRequested || window == IntPtr.Zero)
        return Task.CompletedTask;

      return GetOrStartRead(window);
    }
  }

  internal bool TryGetSelection(IntPtr window, out string? text)
  {
    lock (_gate)
    {
      text = null;
      if (_lifetime.IsCancellationRequested || window == IntPtr.Zero || window != _getForegroundWindow() ||
          _snapshot is not { } snapshot || snapshot.Window != window || snapshot.Revision != _revision ||
          _getTickCount() - snapshot.ReadAt > _maxAgeMs)
        return false;

      text = snapshot.Text;
      return true;
    }
  }

  private Task<string?> GetOrStartRead(IntPtr window)
  {
    if (_pending is { } pending && !pending.Task.IsCompleted && pending.Window == window && pending.Revision == _revision)
      return pending.Task;

    var task = ReadCoreAsync(window, _revision);
    _pending = new PendingRead(window, _revision, task);
    return task;
  }

  private async Task<string?> ReadCoreAsync(IntPtr window, long revision)
  {
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
    timeout.CancelAfter(350);
    string? text = null;
    try
    {
      text = await _readSelectionAsync(window, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
      // A slow or closing application leaves selection state unknown.
    }
    catch (Exception)
    {
      // Background inspection is optional; an unknown result keeps the live copy fallback.
    }

    lock (_gate)
    {
      if (_lifetime.IsCancellationRequested || revision != _revision || window != _getForegroundWindow())
        return null;

      _snapshot = text is null ? null : new Snapshot(window, revision, _getTickCount(), text);
      return text;
    }
  }
}
