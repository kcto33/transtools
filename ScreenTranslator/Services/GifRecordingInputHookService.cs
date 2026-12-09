using System.ComponentModel;
using System.Runtime.InteropServices;

using ScreenTranslator.Interop;

namespace ScreenTranslator.Services;

internal sealed class GifRecordingInputHookService : GifRecordingSessionCoordinator.IGifInputHookService
{
  private readonly GifKeyDisplayState _keys = new();
  private NativeMethods.LowLevelKeyboardProc? _keyboardProc;
  private IntPtr _keyboardHook;

  public event Action? EscapePressed;

  public bool KeyDisplayEnabled
  {
    get => _keys.Enabled;
    set
    {
      _keys.Enabled = value;
      if (value && _keyboardHook != IntPtr.Zero)
      {
        SeedModifiers();
      }
    }
  }

  public string? GetKeyDisplayText() => _keys.GetText();

  public void Install()
  {
    if (_keyboardHook != IntPtr.Zero)
    {
      return;
    }

    _keys.Reset();
    SeedModifiers();
    _keyboardProc = KeyboardHook;
    _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
    if (_keyboardHook == IntPtr.Zero)
    {
      throw new Win32Exception(Marshal.GetLastWin32Error());
    }
  }

  public void Uninstall()
  {
    if (_keyboardHook != IntPtr.Zero)
    {
      NativeMethods.UnhookWindowsHookEx(_keyboardHook);
      _keyboardHook = IntPtr.Zero;
    }
    _keyboardProc = null;
    _keys.Reset();
  }

  public void Dispose() => Uninstall();

  private void SeedModifiers()
  {
    foreach (var key in new[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C })
    {
      if ((NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0)
      {
        _keys.SeedPressedModifier(key);
      }
    }
  }

  private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
  {
    if (nCode >= 0)
    {
      var message = wParam.ToInt32();
      var isDown = message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
      if (isDown || message is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP)
      {
        var data = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        _keys.OnKeyChanged((int)data.vkCode, isDown);
        if (isDown && data.vkCode == NativeMethods.VK_ESCAPE)
        {
          EscapePressed?.Invoke();
        }
      }
    }

    // Observe only: every key still reaches the target application and other hooks.
    return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
  }
}
