using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

using ScreenTranslator.Interop;

using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Services;

/// <summary>
/// Coordinates zero-flash DWM presentation for full-screen hardware-accelerated screenshot overlays:
/// disables Win11 open/close animations, suppresses Win32 background erase, positions the hidden HWND
/// at exact target monitor bounds before Show, and cloaks until WPF's first GPU frame is composed.
/// </summary>
internal sealed class OverlayWindowPresenter : IDisposable
{
  private static readonly TimeSpan RevealSafetyTimeout = TimeSpan.FromMilliseconds(120);

  private Window? _window;
  private HwndSource? _hwndSource;
  private HwndSourceHook? _hwndHook;
  private DispatcherTimer? _revealFallbackTimer;
  private IntPtr _hwnd;
  private bool _isCloaked;
  private bool _revealPending;
  private bool _disposed;

  internal bool IsCloaked => _isCloaked;
  internal bool IsRevealPending => _revealPending;

  internal void Attach(Window window, WinRect targetBoundsPx, bool cloakOnAttach)
  {
    if (_disposed)
    {
      return;
    }

    _window = window;
    var hwnd = new WindowInteropHelper(window).Handle;
    if (hwnd == IntPtr.Zero)
    {
      return;
    }

    _hwnd = hwnd;

    var cornerPreference = NativeMethods.DWMWCP_DONOTROUND;
    _ = NativeMethods.DwmSetWindowAttribute(
      hwnd,
      NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
      ref cornerPreference,
      sizeof(int));

    var disableTransitions = 1;
    _ = NativeMethods.DwmSetWindowAttribute(
      hwnd,
      NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED,
      ref disableTransitions,
      sizeof(int));

    if (cloakOnAttach)
    {
      SetCloaked(cloaked: true);
    }

    if (targetBoundsPx.Width > 0 && targetBoundsPx.Height > 0)
    {
      // Move the still-hidden HWND to its exact physical monitor rect before ShowWindow
      // so Windows resolves the true target monitor DPI without flashing on the primary monitor.
      ScreenMetricsService.PositionWindowAtPixelBounds(window, targetBoundsPx, showWindow: false);
    }

    AttachWndProcHook(hwnd);
  }

  internal void ScheduleRevealAfterFirstFrame()
  {
    if (_disposed || !_isCloaked || _revealPending || _hwnd == IntPtr.Zero)
    {
      return;
    }

    _revealPending = true;
    CompositionTarget.Rendering += OnCompositionTargetRendering;

    var dispatcher = _window?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    _revealFallbackTimer = new DispatcherTimer(RevealSafetyTimeout, DispatcherPriority.Send, OnRevealFallbackTick, dispatcher);
    _revealFallbackTimer.Start();
  }

  internal void CloakForHideOrClose()
  {
    CancelPendingReveal();
    if (_hwnd != IntPtr.Zero)
    {
      SetCloaked(cloaked: true);
    }
  }

  internal static IntPtr HandleWindowMessage(int msg, ref bool handled)
  {
    if (msg == NativeMethods.WM_ERASEBKGND)
    {
      handled = true;
      return new IntPtr(1);
    }

    return IntPtr.Zero;
  }

  public void Dispose()
  {
    if (_disposed)
    {
      return;
    }

    _disposed = true;
    CancelPendingReveal();

    if (_hwndSource is not null && _hwndHook is not null)
    {
      try
      {
        _hwndSource.RemoveHook(_hwndHook);
      }
      catch
      {
        // Best-effort cleanup during window teardown.
      }
    }

    _hwndHook = null;
    _hwndSource = null;
    _window = null;
    _hwnd = IntPtr.Zero;
    _isCloaked = false;
  }

  private void AttachWndProcHook(IntPtr hwnd)
  {
    if (_hwndSource is not null)
    {
      return;
    }

    var source = HwndSource.FromHwnd(hwnd);
    if (source is null)
    {
      return;
    }

    _hwndSource = source;
    _hwndHook = WndProc;
    _hwndSource.AddHook(_hwndHook);
  }

  private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
  {
    return HandleWindowMessage(msg, ref handled);
  }

  private void OnCompositionTargetRendering(object? sender, EventArgs e)
  {
    CompleteReveal();
  }

  private void OnRevealFallbackTick(object? sender, EventArgs e)
  {
    CompleteReveal();
  }

  private void CompleteReveal()
  {
    if (!_revealPending)
    {
      return;
    }

    CancelPendingReveal();
    if (_disposed || _hwnd == IntPtr.Zero || !_isCloaked)
    {
      return;
    }

    try
    {
      // Ensure DWM has composed WPF's presented GPU frame before uncloaking.
      _ = NativeMethods.DwmFlush();
    }
    catch
    {
      // Best effort; uncloak regardless.
    }

    SetCloaked(cloaked: false);
  }

  private void CancelPendingReveal()
  {
    if (_revealPending)
    {
      _revealPending = false;
      CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    if (_revealFallbackTimer is not null)
    {
      _revealFallbackTimer.Stop();
      _revealFallbackTimer.Tick -= OnRevealFallbackTick;
      _revealFallbackTimer = null;
    }
  }

  private void SetCloaked(bool cloaked)
  {
    if (_hwnd == IntPtr.Zero)
    {
      return;
    }

    var value = cloaked ? 1 : 0;
    try
    {
      var hr = NativeMethods.DwmSetWindowAttribute(
        _hwnd,
        NativeMethods.DWMWA_CLOAK,
        ref value,
        sizeof(int));
      if (hr == 0)
      {
        _isCloaked = cloaked;
      }
      else if (!cloaked)
      {
        _isCloaked = false;
      }
    }
    catch
    {
      if (!cloaked)
      {
        _isCloaked = false;
      }
    }
  }
}
