using System.Runtime.InteropServices;
using System.Text;

using ScreenTranslator.Interop;

using DrawingPoint = System.Drawing.Point;
using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Services;

/// <summary>
/// Lightweight Win32/DWM top-level window bounds snapshot for click-to-select window capture.
/// Allocates only a small list of rectangles (no bitmaps, zero steady-state memory).
/// </summary>
internal static class WindowBoundsDetector
{
  private const int MinWindowDimensionPx = 32;
  private const int MaxCapturedWindows = 64;

  private static readonly HashSet<string> IgnoredWindowClasses = new(StringComparer.OrdinalIgnoreCase)
  {
    "Progman",
    "WorkerW",
    "ApplicationManager_DesktopShellWindow",
    "Windows.UI.Core.CoreWindow",
  };

  internal static IReadOnlyList<WinRect> CaptureVisibleWindowRects(WinRect clipBoundsPx)
  {
    if (clipBoundsPx.Width <= 0 || clipBoundsPx.Height <= 0)
    {
      return [];
    }

    var results = new List<WinRect>(24);
    var classNameBuffer = new StringBuilder(128);

    _ = NativeMethods.EnumWindows((hwnd, _) =>
    {
      if (results.Count >= MaxCapturedWindows)
      {
        return false;
      }

      if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
      {
        return true;
      }

      var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
      if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0)
      {
        return true;
      }

      if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
          cloaked != 0)
      {
        return true;
      }

      classNameBuffer.Clear();
      var len = NativeMethods.GetClassName(hwnd, classNameBuffer, classNameBuffer.Capacity);
      if (len > 0 && IgnoredWindowClasses.Contains(classNameBuffer.ToString()))
      {
        return true;
      }

      if (!TryGetVisibleWindowRect(hwnd, out var windowRect))
      {
        return true;
      }

      var clipped = WinRect.Intersect(clipBoundsPx, windowRect);
      if (clipped.Width < MinWindowDimensionPx || clipped.Height < MinWindowDimensionPx)
      {
        return true;
      }

      if (results.Count == 0 || results[^1] != clipped)
      {
        results.Add(clipped);
      }

      return true;
    }, IntPtr.Zero);

    return results;
  }

  internal static WinRect? HitTestWindow(IReadOnlyList<WinRect>? windowsFrontToBack, DrawingPoint cursorPx)
  {
    if (windowsFrontToBack is not { Count: > 0 })
    {
      return null;
    }

    for (var i = 0; i < windowsFrontToBack.Count; i++)
    {
      var rect = windowsFrontToBack[i];
      if (rect.Contains(cursorPx))
      {
        return rect;
      }
    }

    return null;
  }

  private static bool TryGetVisibleWindowRect(IntPtr hwnd, out WinRect rect)
  {
    if (NativeMethods.DwmGetWindowAttribute(
          hwnd,
          NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
          out NativeMethods.RECT dwmRect,
          Marshal.SizeOf<NativeMethods.RECT>()) == 0)
    {
      rect = WinRect.FromLTRB(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
      return rect.Width > 0 && rect.Height > 0;
    }

    if (NativeMethods.GetWindowRect(hwnd, out var winRect))
    {
      rect = WinRect.FromLTRB(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom);
      return rect.Width > 0 && rect.Height > 0;
    }

    rect = WinRect.Empty;
    return false;
  }
}
