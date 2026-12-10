using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;

using Screen = System.Windows.Forms.Screen;
using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Services;

internal static class ScreenCaptureService
{
  private const double ScreenCaptureDpi = 96.0;
  private const long MemoryPressureThresholdBytes = 1024 * 1024;
  private static readonly ConditionalWeakTable<BitmapSource, NativeMemoryPressureLease> NativePressureLeases = new();

  internal static IReadOnlyList<WinRect> ResolveMonitorCaptureRects(
    WinRect targetBounds,
    IReadOnlyList<WinRect> monitorBounds)
  {
    if (targetBounds.Width <= 0 || targetBounds.Height <= 0)
    {
      return [];
    }

    var rects = new List<WinRect>(monitorBounds.Count);
    foreach (var monitor in monitorBounds)
    {
      var intersection = WinRect.Intersect(targetBounds, monitor);
      if (intersection.Width > 0 && intersection.Height > 0)
      {
        rects.Add(intersection);
      }
    }

    if (rects.Count == 0)
    {
      rects.Add(targetBounds);
    }

    return rects;
  }

  internal static BitmapSource CaptureRegion(WinRect bounds, IReadOnlyList<WinRect>? monitorBounds = null)
  {
    if (bounds.Width <= 0 || bounds.Height <= 0)
    {
      throw new ArgumentOutOfRangeException(nameof(bounds), "Capture bounds must have positive width and height.");
    }

    var activeMonitors = monitorBounds ?? Screen.AllScreens.Select(s => s.Bounds).ToArray();
    var captureRects = ResolveMonitorCaptureRects(bounds, activeMonitors);

    var stride = checked(bounds.Width * 4);
    var totalBytes = checked((long)stride * bounds.Height);
    var maxSizeHigh = (uint)(totalBytes >> 32);
    var maxSizeLow = (uint)(totalBytes & 0xFFFFFFFF);

    var screenDc = IntPtr.Zero;
    var memDc = IntPtr.Zero;
    var sectionHandle = IntPtr.Zero;
    var hBitmap = IntPtr.Zero;
    var previousBitmap = IntPtr.Zero;

    try
    {
      screenDc = NativeMethods.GetDC(IntPtr.Zero);
      if (screenDc == IntPtr.Zero)
      {
        throw new Win32Exception(Marshal.GetLastWin32Error(), "GetDC(0) failed.");
      }

      memDc = NativeMethods.CreateCompatibleDC(screenDc);
      if (memDc == IntPtr.Zero)
      {
        throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");
      }

      sectionHandle = NativeMethods.CreateFileMapping(
        NativeMethods.INVALID_HANDLE_VALUE,
        IntPtr.Zero,
        NativeMethods.PAGE_READWRITE,
        maxSizeHigh,
        maxSizeLow,
        null);
      if (sectionHandle == IntPtr.Zero)
      {
        throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateFileMapping failed.");
      }

      var bmi = new NativeMethods.BITMAPINFO
      {
        bmiHeader = new NativeMethods.BITMAPINFOHEADER
        {
          biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
          biWidth = bounds.Width,
          biHeight = -bounds.Height, // Top-down DIB so scanlines match WPF directly
          biPlanes = 1,
          biBitCount = 32,
          biCompression = NativeMethods.BI_RGB,
        },
      };

      hBitmap = NativeMethods.CreateDIBSection(
        memDc,
        ref bmi,
        NativeMethods.DIB_RGB_COLORS,
        out var bits,
        sectionHandle,
        0);
      if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
      {
        throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateDIBSection failed.");
      }

      previousBitmap = NativeMethods.SelectObject(memDc, hBitmap);
      foreach (var rect in captureRects)
      {
        NativeMethods.BitBlt(
          memDc,
          rect.Left - bounds.Left,
          rect.Top - bounds.Top,
          rect.Width,
          rect.Height,
          screenDc,
          rect.Left,
          rect.Top,
          NativeMethods.SRCCOPY);
      }

      NativeMethods.GdiFlush();

      if (previousBitmap != IntPtr.Zero)
      {
        NativeMethods.SelectObject(memDc, previousBitmap);
        previousBitmap = IntPtr.Zero;
      }

      NativeMethods.DeleteObject(hBitmap);
      hBitmap = IntPtr.Zero;

      NativeMethods.DeleteDC(memDc);
      memDc = IntPtr.Zero;

      NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
      screenDc = IntPtr.Zero;

      // Zero-copy WPF BitmapSource backed directly by the file mapping section (opaque Bgr32).
      var interopBitmap = Imaging.CreateBitmapSourceFromMemorySection(
        sectionHandle,
        bounds.Width,
        bounds.Height,
        PixelFormats.Bgr32,
        stride,
        0);

      if (interopBitmap.CanFreeze)
      {
        interopBitmap.Freeze();
        TrackNativeMemoryPressure(interopBitmap, totalBytes);
        return interopBitmap;
      }

      // Fallback if the platform cannot freeze InteropBitmap: copy once into a frozen BitmapSource.
      return CaptureFallbackBitmapSource(bounds);
    }
    finally
    {
      if (previousBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
      {
        NativeMethods.SelectObject(memDc, previousBitmap);
      }

      if (hBitmap != IntPtr.Zero)
      {
        NativeMethods.DeleteObject(hBitmap);
      }

      if (memDc != IntPtr.Zero)
      {
        NativeMethods.DeleteDC(memDc);
      }

      if (screenDc != IntPtr.Zero)
      {
        NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
      }

      if (sectionHandle != IntPtr.Zero)
      {
        NativeMethods.CloseHandle(sectionHandle);
      }
    }
  }

  private static BitmapSource CaptureFallbackBitmapSource(WinRect bounds)
  {
    using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
    using var graphics = System.Drawing.Graphics.FromImage(bitmap);
    graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);

    var bitmapData = bitmap.LockBits(
      new WinRect(0, 0, bitmap.Width, bitmap.Height),
      System.Drawing.Imaging.ImageLockMode.ReadOnly,
      bitmap.PixelFormat);
    try
    {
      var source = BitmapSource.Create(
        bitmapData.Width,
        bitmapData.Height,
        ScreenCaptureDpi,
        ScreenCaptureDpi,
        PixelFormats.Bgr32,
        null,
        bitmapData.Scan0,
        bitmapData.Stride * bitmapData.Height,
        bitmapData.Stride);
      source.Freeze();
      return source;
    }
    finally
    {
      bitmap.UnlockBits(bitmapData);
    }
  }

  private static void TrackNativeMemoryPressure(BitmapSource source, long bytes)
  {
    if (bytes < MemoryPressureThresholdBytes)
      return;

    NativePressureLeases.Add(source, new NativeMemoryPressureLease(bytes));
  }

  private sealed class NativeMemoryPressureLease
  {
    private readonly long _bytes;

    public NativeMemoryPressureLease(long bytes)
    {
      _bytes = bytes;
      GC.AddMemoryPressure(bytes);
    }

    ~NativeMemoryPressureLease()
    {
      GC.RemoveMemoryPressure(_bytes);
    }
  }
}
