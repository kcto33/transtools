using System.Runtime.InteropServices;
using ScreenTranslator.Interop;

namespace ScreenTranslator.Services;

internal sealed class SelectedTextPrefetchService : IDisposable
{
  private const uint EventSystemForeground = 0x0003;
  private const uint EventObjectFocus = 0x8005;
  private const uint EventObjectValueChange = 0x800E;
  private const uint EventObjectTextSelectionChanged = 0x8014;
  private const uint RootAncestor = 2;
  private const int VkMiddleButton = 0x04;
  private const int RefreshIntervalMs = 300;
  private static SelectedTextPrefetchService? _current;

  private readonly Func<IEnumerable<string>> _getCaptureHotkeys;
  private readonly CancellationTokenSource _lifetime = new();
  private readonly NativeMethods.LowLevelMouseProc _mouseCallback;
  private readonly NativeMethods.LowLevelKeyboardProc _keyboardCallback;
  private readonly NativeMethods.WinEventProc _windowCallback;
  private readonly SelectedTextProbeCache _cache;
  private readonly System.Threading.Timer _timer;
  private (uint Modifiers, uint Key)[] _captureHotkeys = [];
  private IntPtr _mouseHook;
  private IntPtr _keyboardHook;
  private IntPtr _foregroundHook;
  private IntPtr _selectionHook;
  private int _refreshing;
  private int _disposed;

  private SelectedTextPrefetchService(Func<IEnumerable<string>> getCaptureHotkeys)
  {
    _getCaptureHotkeys = getCaptureHotkeys;
    _cache = new SelectedTextProbeCache(GetForeignForegroundWindow, SelectedTextAutomation.ReadAsync, _lifetime.Token);
    _mouseCallback = OnMouseInput;
    _keyboardCallback = OnKeyboardInput;
    _windowCallback = OnWindowEvent;
    _timer = new System.Threading.Timer(_ => BeginRefresh(), null, Timeout.Infinite, Timeout.Infinite);
  }

  internal static SelectedTextPrefetchService? Current => Volatile.Read(ref _current);

  internal static SelectedTextPrefetchService? TryStart(Func<IEnumerable<string>> getCaptureHotkeys)
  {
    var service = new SelectedTextPrefetchService(getCaptureHotkeys);
    try
    {
      service.RefreshHotkeys();
      service._mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, service._mouseCallback, IntPtr.Zero, 0);
      service._keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, service._keyboardCallback, IntPtr.Zero, 0);
      service._foregroundHook = NativeMethods.SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, service._windowCallback, 0, 0, 0);
      service._selectionHook = NativeMethods.SetWinEventHook(EventObjectFocus, EventObjectTextSelectionChanged, IntPtr.Zero, service._windowCallback, 0, 0, 0);
      if (service._mouseHook == IntPtr.Zero || service._keyboardHook == IntPtr.Zero ||
          service._foregroundHook == IntPtr.Zero || service._selectionHook == IntPtr.Zero)
      {
        service.Dispose();
        return null;
      }

      Volatile.Write(ref _current, service);
      service._timer.Change(0, RefreshIntervalMs);
      return service;
    }
    catch
    {
      service.Dispose();
      return null;
    }
  }

  internal Task<string?> ReadAsync(IntPtr window, CancellationToken ct) => _cache.ReadAsync(window, ct);

  internal bool TryGetSelection(IntPtr window, out string? text) => _cache.TryGetSelection(window, out text);

  private void Invalidate()
  {
    if (Volatile.Read(ref _disposed) != 0)
      return;

    _cache.Invalidate();
    try { _timer.Change(25, RefreshIntervalMs); }
    catch (ObjectDisposedException) { }
  }

  private IntPtr OnMouseInput(int code, IntPtr message, IntPtr data)
  {
    if (code >= 0 && message.ToInt32() is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONUP or
        NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_RBUTTONUP or NativeMethods.WM_MBUTTONDOWN or
        NativeMethods.WM_MBUTTONUP or NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL)
      Invalidate();

    return NativeMethods.CallNextHookEx(_mouseHook, code, message, data);
  }

  private IntPtr OnKeyboardInput(int code, IntPtr message, IntPtr data)
  {
    if (code >= 0 && message.ToInt32() is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)
    {
      var input = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(data);
      // Our read-only copy must not discard a slower selection read already in flight.
      if (input.dwExtraInfo != SelectedTextCaptureService.CopyInputTag &&
          ShouldInvalidateKey(input.vkCode, GetCurrentModifiers(), Volatile.Read(ref _captureHotkeys)))
        Invalidate();
    }

    return NativeMethods.CallNextHookEx(_keyboardHook, code, message, data);
  }

  private void OnWindowEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint threadId, uint eventTime)
  {
    if (eventType == EventSystemForeground)
    {
      Invalidate();
      return;
    }

    if (eventType is not (EventObjectFocus or EventObjectValueChange or EventObjectTextSelectionChanged or >= 0x8006 and <= 0x8009))
      return;

    if (window == IntPtr.Zero || NativeMethods.GetAncestor(window, RootAncestor) == NativeMethods.GetForegroundWindow())
      Invalidate();
  }

  private static uint GetCurrentModifiers()
  {
    return (IsKeyDown(0x12) ? 1u : 0) | (IsKeyDown(0x11) ? 2u : 0) |
           (IsKeyDown(0x10) ? 4u : 0) | (IsKeyDown(0x5B) || IsKeyDown(0x5C) ? 8u : 0);
  }

  internal static bool ShouldInvalidateKey(uint key, uint modifiers, IReadOnlyList<(uint Modifiers, uint Key)> captureHotkeys)
  {
    if (IsModifierKey(key))
      return false;

    foreach (var hotkey in captureHotkeys)
    {
      if (hotkey.Key == key && hotkey.Modifiers == modifiers)
        return false;
    }
    return true;
  }

  private void RefreshHotkeys()
  {
    var hotkeys = new List<(uint Modifiers, uint Key)>();
    foreach (var value in _getCaptureHotkeys())
    {
      if (HotkeyService.TryParseHotkey(value, out var modifiers, out var key, out _))
        hotkeys.Add((modifiers, key));
    }
    Volatile.Write(ref _captureHotkeys, hotkeys.ToArray());
  }

  private void BeginRefresh()
  {
    if (Volatile.Read(ref _disposed) == 0 && Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
      _ = RefreshAsync();
  }

  private async Task RefreshAsync()
  {
    try
    {
      RefreshHotkeys();
      await _cache.RefreshAsync().ConfigureAwait(false);
    }
    catch (Exception)
    {
      // Unsupported accessibility providers must not affect the tray or input hooks.
    }
    finally
    {
      Volatile.Write(ref _refreshing, 0);
    }
  }

  private static IntPtr GetForeignForegroundWindow()
  {
    if (IsKeyDown(NativeMethods.VK_LBUTTON) || IsKeyDown(NativeMethods.VK_RBUTTON) || IsKeyDown(VkMiddleButton))
      return IntPtr.Zero;

    var window = NativeMethods.GetForegroundWindow();
    NativeMethods.GetWindowThreadProcessId(window, out var processId);
    return processId == Environment.ProcessId ? IntPtr.Zero : window;
  }

  internal static bool IsModifierKey(uint key) => key is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;

  private static bool IsKeyDown(int key) => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0;

  public void Dispose()
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
      return;

    Interlocked.CompareExchange(ref _current, null, this);
    _lifetime.Cancel();
    _timer.Dispose();
    if (_mouseHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_mouseHook);
    if (_keyboardHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_keyboardHook);
    if (_foregroundHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_foregroundHook);
    if (_selectionHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_selectionHook);
    _cache.Invalidate();
    _lifetime.Dispose();
  }
}
