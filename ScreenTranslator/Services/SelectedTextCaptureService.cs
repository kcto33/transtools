using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Windows;
using ScreenTranslator.Interop;
using WpfClipboard = System.Windows.Clipboard;
using WpfDataObject = System.Windows.IDataObject;
using WpfTextDataFormat = System.Windows.TextDataFormat;

namespace ScreenTranslator.Services;

public sealed class SelectedTextCaptureService
{
  private const int ClipboardRetryBudgetMs = 120;
  private const int AutomationBudgetMs = 150;
  internal static readonly IntPtr CopyInputTag = new(0x54524350);
  private static readonly SemaphoreSlim ClipboardCaptureGate = new(1, 1);

  private readonly IPlatform _platform;
  private readonly Func<IDisposable?> _suppressClipboardHistory;
  private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
  private readonly int _timeoutMs;
  private readonly int _settleDelayMs;
  private readonly int _pollIntervalMs;

  public SelectedTextCaptureService(
    ClipboardHistoryService? clipboardHistory = null,
    int timeoutMs = 360,
    int settleDelayMs = 0,
    int pollIntervalMs = 10)
    : this(
      new Platform(),
      () => clipboardHistory?.SuppressTracking(),
      (delay, ct) => Task.Delay(delay, ct),
      timeoutMs,
      settleDelayMs,
      pollIntervalMs)
  {
  }

  internal SelectedTextCaptureService(
    IPlatform platform,
    Func<IDisposable?> suppressClipboardHistory,
    int timeoutMs = 360,
    int settleDelayMs = 0,
    int pollIntervalMs = 10)
    : this(
      platform,
      suppressClipboardHistory,
      (delay, ct) => Task.Delay(delay, ct),
      timeoutMs,
      settleDelayMs,
      pollIntervalMs)
  {
  }

  internal SelectedTextCaptureService(
    IPlatform platform,
    Func<IDisposable?> suppressClipboardHistory,
    Func<TimeSpan, CancellationToken, Task> delayAsync,
    int timeoutMs = 360,
    int settleDelayMs = 0,
    int pollIntervalMs = 10)
  {
    _platform = platform;
    _suppressClipboardHistory = suppressClipboardHistory;
    _delayAsync = delayAsync;
    _timeoutMs = Math.Max(1, timeoutMs);
    _settleDelayMs = Math.Max(0, settleDelayMs);
    _pollIntervalMs = Math.Max(1, pollIntervalMs);
  }

  public Task<string?> TryCaptureAsync(CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    return TryCaptureBoundedAsync(ct);
  }

  private async Task<string?> TryCaptureBoundedAsync(CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budgetCts.CancelAfter(TimeSpan.FromMilliseconds((long)_timeoutMs + _settleDelayMs + ClipboardRetryBudgetMs + AutomationBudgetMs));
    try
    {
      // Bound the entire probe, including clipboard snapshot and restoration.
      return await TryCaptureCoreAsync(budgetCts.Token).WaitAsync(budgetCts.Token);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return null;
    }
  }

  private async Task<string?> TryCaptureCoreAsync(CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (!_platform.CanCapture())
      return null;

    using (var automation = CancellationTokenSource.CreateLinkedTokenSource(ct))
    {
      automation.CancelAfter(AutomationBudgetMs);
      try
      {
        var selected = await _platform.ReadSelectedTextAsync(automation.Token).WaitAsync(automation.Token);
        ct.ThrowIfCancellationRequested();
        // An empty selection is conclusive; null means the provider could not read it.
        if (selected is not null)
          return string.IsNullOrWhiteSpace(selected) ? null : selected.Trim();
      }
      catch (OperationCanceledException) when (!ct.IsCancellationRequested)
      {
        // A slow accessibility provider must not prevent the clipboard fallback.
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        // Some applications do not implement an accessible text selection.
      }
    }

    // Accessibility reads never touch the clipboard and need not queue behind a copy probe.
    await ClipboardCaptureGate.WaitAsync(ct);
    try
    {
      var copiedText = await TryCaptureClipboardAsync(ct);
      if (!string.IsNullOrWhiteSpace(copiedText))
        return copiedText;

      // A slower prefetch may have found the selection while the copy fallback was waiting.
      return _platform.TryGetPrefetchedSelection(out var selected) && !string.IsNullOrWhiteSpace(selected)
        ? selected.Trim()
        : null;
    }
    finally
    {
      ClipboardCaptureGate.Release();
    }
  }

  private async Task<string?> TryCaptureClipboardAsync(CancellationToken ct)
  {
    ClipboardSnapshot? snapshot = null;
    var restoreClipboard = false;
    uint? copiedSequence = null;
    using var suppression = _suppressClipboardHistory();

    try
    {
      var originalSequence = _platform.GetClipboardSequenceNumber();
      try
      {
        snapshot = await _platform.CaptureClipboardAsync(ct);
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch
      {
        // Invalid or delayed clipboard formats should not block selected-text capture.
      }

      if (_settleDelayMs > 0)
        await _delayAsync(TimeSpan.FromMilliseconds(_settleDelayMs), ct);

      ct.ThrowIfCancellationRequested();
      restoreClipboard = snapshot is not null;
      await _platform.SendCopyAsync(ct);

      var attempts = Math.Max(1, (int)Math.Ceiling((double)_timeoutMs / _pollIntervalMs));
      for (var attempt = 0; attempt < attempts; attempt++)
      {
        ct.ThrowIfCancellationRequested();

        var currentSequence = _platform.GetClipboardSequenceNumber();
        if (currentSequence == originalSequence)
        {
          if (attempt + 1 < attempts)
            await _delayAsync(TimeSpan.FromMilliseconds(_pollIntervalMs), ct);
          continue;
        }

        copiedSequence = currentSequence;
        var text = await _platform.ReadClipboardTextAsync(ct);
        if (!string.IsNullOrWhiteSpace(text))
          return text.Trim();

        if (attempt + 1 < attempts)
          await _delayAsync(TimeSpan.FromMilliseconds(_pollIntervalMs), ct);
      }
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch
    {
      return null;
    }
    finally
    {
      if (snapshot is not null && restoreClipboard && copiedSequence is uint expectedSequence)
      {
        try
        {
          await _platform.RestoreClipboardAsync(snapshot, expectedSequence, CancellationToken.None)
            .WaitAsync(TimeSpan.FromMilliseconds(ClipboardRetryBudgetMs));
        }
        catch
        {
          // Restoration is best effort and must not discard text that has already been captured.
        }
      }
    }

    return null;
  }

  internal interface IPlatform
  {
    bool CanCapture();
    // Empty means a readable selection with no text; null allows the copy fallback.
    Task<string?> ReadSelectedTextAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    bool TryGetPrefetchedSelection(out string? text)
    {
      text = null;
      return false;
    }
    Task<ClipboardSnapshot> CaptureClipboardAsync(CancellationToken ct);
    Task ClearClipboardAsync(CancellationToken ct);
    uint GetClipboardSequenceNumber();
    Task<string?> ReadClipboardTextAsync(CancellationToken ct);
    Task RestoreClipboardAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken ct);
    Task SendCopyAsync(CancellationToken ct);
  }

  internal sealed class ClipboardSnapshot
  {
    public ClipboardSnapshot(string? text, bool hasData)
      : this(null, text, hasData)
    {
    }

    public ClipboardSnapshot(WpfDataObject? dataObject, string? text, bool hasData)
    {
      DataObject = dataObject;
      Text = text;
      HasData = hasData;
    }

    public WpfDataObject? DataObject { get; }
    public string? Text { get; }
    public bool HasData { get; }
  }

  private sealed class Platform : IPlatform
  {
    private IntPtr _captureWindow;

    public bool CanCapture()
    {
      _captureWindow = NativeMethods.GetForegroundWindow();
      return _captureWindow != IntPtr.Zero;
    }

    public async Task<string?> ReadSelectedTextAsync(CancellationToken ct)
    {
      var window = _captureWindow;
      var prefetch = SelectedTextPrefetchService.Current;
      var selected = await (prefetch is null
        ? SelectedTextAutomation.ReadAsync(window, ct)
        : prefetch.ReadAsync(window, ct)).ConfigureAwait(false);
      return NativeMethods.GetForegroundWindow() == window ? selected : null;
    }

    public bool TryGetPrefetchedSelection(out string? text)
    {
      text = null;
      return NativeMethods.GetForegroundWindow() == _captureWindow &&
             SelectedTextPrefetchService.Current?.TryGetSelection(_captureWindow, out text) == true;
    }

    public async Task<ClipboardSnapshot> CaptureClipboardAsync(CancellationToken ct)
    {
      for (var attempt = 0; attempt < 3; attempt++)
      {
        ct.ThrowIfCancellationRequested();
        try
        {
          var text = await ClipboardThread.InvokeAsync(() =>
            WpfClipboard.ContainsText(WpfTextDataFormat.UnicodeText)
              ? WpfClipboard.GetText(WpfTextDataFormat.UnicodeText)
              : null, ct);
          return string.IsNullOrEmpty(text)
            ? new ClipboardSnapshot(null, null, hasData: true)
            : new ClipboardSnapshot(null, text, hasData: true);
        }
        catch (Exception ex) when (IsClipboardBusy(ex))
        {
          await Task.Delay(20 * (attempt + 1), ct);
        }
      }

      return new ClipboardSnapshot(null, null, hasData: true);
    }

    public async Task ClearClipboardAsync(CancellationToken ct)
    {
      for (var attempt = 0; attempt < 3; attempt++)
      {
        ct.ThrowIfCancellationRequested();
        try
        {
          await ClipboardThread.InvokeAsync(() =>
          {
            WpfClipboard.Clear();
            return true;
          }, ct);
          return;
        }
        catch (Exception ex) when (IsClipboardBusy(ex))
        {
          await Task.Delay(20 * (attempt + 1), ct);
        }
      }
    }

    public async Task<string?> ReadClipboardTextAsync(CancellationToken ct)
    {
      for (var attempt = 0; attempt < 3; attempt++)
      {
        ct.ThrowIfCancellationRequested();
        try
        {
          return await ClipboardThread.InvokeAsync(() =>
            WpfClipboard.ContainsText(WpfTextDataFormat.UnicodeText)
              ? WpfClipboard.GetText(WpfTextDataFormat.UnicodeText)
              : null, ct);
        }
        catch (Exception ex) when (IsClipboardBusy(ex))
        {
          await Task.Delay(20 * (attempt + 1), ct);
        }
      }

      return null;
    }

    public uint GetClipboardSequenceNumber() => NativeMethods.GetClipboardSequenceNumber();

    public async Task RestoreClipboardAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken ct)
    {
      for (var attempt = 0; attempt < 3; attempt++)
      {
        ct.ThrowIfCancellationRequested();
        try
        {
          await ClipboardThread.InvokeAsync(() =>
          {
            // A timed-out OLE read can finish later. Never overwrite a newer
            // clipboard value while restoring this probe's snapshot.
            if (NativeMethods.GetClipboardSequenceNumber() != expectedSequence)
              return false;

            if (snapshot.DataObject is not null)
            {
              WpfClipboard.SetDataObject(snapshot.DataObject, true);
            }
            else if (!string.IsNullOrEmpty(snapshot.Text))
            {
              WpfClipboard.SetText(snapshot.Text, WpfTextDataFormat.UnicodeText);
            }
            else if (!snapshot.HasData)
            {
              WpfClipboard.Clear();
            }

            return true;
          }, ct);
          return;
        }
        catch (Exception ex) when (IsClipboardBusy(ex))
        {
          await Task.Delay(20 * (attempt + 1), ct);
        }
      }
    }

    public async Task SendCopyAsync(CancellationToken ct)
    {
      ct.ThrowIfCancellationRequested();
      while (HotkeyService.HasCopyInterferingModifiers())
        await Task.Delay(12, ct);
      ct.ThrowIfCancellationRequested();
      if (NativeMethods.GetForegroundWindow() != _captureWindow)
        throw new InvalidOperationException("The selected-text target is no longer in the foreground.");

      var inputs = new List<NativeMethods.INPUT>();
      var controlHeld = (NativeMethods.GetAsyncKeyState((int)NativeMethods.VK_CONTROL) & 0x8000) != 0;
      if (!controlHeld)
        inputs.Add(CreateKeyInput(NativeMethods.VK_CONTROL, 0));
      inputs.Add(CreateKeyInput(NativeMethods.VK_C, 0));
      inputs.Add(CreateKeyInput(NativeMethods.VK_C, NativeMethods.KEYEVENTF_KEYUP));
      if (!controlHeld)
        inputs.Add(CreateKeyInput(NativeMethods.VK_CONTROL, NativeMethods.KEYEVENTF_KEYUP));

      var sent = NativeMethods.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<NativeMethods.INPUT>());
      if (sent != inputs.Count)
      {
        var error = Marshal.GetLastWin32Error();
        if (sent > 0)
        {
          var release = new List<NativeMethods.INPUT> { CreateKeyInput(NativeMethods.VK_C, NativeMethods.KEYEVENTF_KEYUP) };
          if (!controlHeld)
            release.Add(CreateKeyInput(NativeMethods.VK_CONTROL, NativeMethods.KEYEVENTF_KEYUP));
          NativeMethods.SendInput((uint)release.Count, release.ToArray(), Marshal.SizeOf<NativeMethods.INPUT>());
        }
        throw new Win32Exception(error);
      }
    }

    private static NativeMethods.INPUT CreateKeyInput(uint virtualKey, uint flags)
    {
      return new NativeMethods.INPUT
      {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION
        {
          ki = new NativeMethods.KEYBDINPUT
          {
            wVk = (ushort)virtualKey,
            dwFlags = flags,
            dwExtraInfo = CopyInputTag,
          }
        }
      };
    }

    private static bool IsClipboardBusy(Exception ex) =>
      ex is COMException || ex is ExternalException;
  }
}
