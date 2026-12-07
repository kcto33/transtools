using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenTranslator.Services;

public static class AppIconService
{
  private const string ResourceUriString = "pack://application:,,,/transtools;component/Assets/tray.ico";
  private static readonly object Sync = new();
  private static BitmapFrame? _cachedWindowIcon;
  private static ImageSource? _cachedBrandImage;

  public static void ApplyWindowIcon(Window window)
  {
    ArgumentNullException.ThrowIfNull(window);

    var icon = TryGetWindowIcon();
    if (icon is not null)
    {
      window.Icon = icon;
    }
  }

  public static ImageSource? TryGetWindowIcon()
  {
    lock (Sync)
    {
      if (_cachedWindowIcon is not null)
        return _cachedWindowIcon;

      _cachedWindowIcon = TryDecodeWindowIconFrame();
      return _cachedWindowIcon;
    }
  }

  public static ImageSource? TryGetBrandImage()
  {
    lock (Sync)
    {
      if (_cachedBrandImage is not null)
        return _cachedBrandImage;

      _cachedBrandImage = TryDecodeBrandImage();
      return _cachedBrandImage;
    }
  }

  public static System.Drawing.Icon CreateTrayIcon(out bool owned)
  {
    var targetSize = SystemInformation.SmallIconSize;

    // 1. Embedded WPF pack resource
    try
    {
      var streamInfo = System.Windows.Application.GetResourceStream(new Uri(ResourceUriString, UriKind.Absolute));
      if (streamInfo?.Stream is not null)
      {
        using var stream = streamInfo.Stream;
        using var fullIcon = new System.Drawing.Icon(stream);
        owned = true;
        return new System.Drawing.Icon(fullIcon, targetSize);
      }
    }
    catch
    {
      // Fall through to disk / executable fallbacks.
    }

    // 2. Disk locations
    foreach (var assetIcon in GetCandidateIconPaths())
    {
      if (!File.Exists(assetIcon))
        continue;

      try
      {
        owned = true;
        return new System.Drawing.Icon(assetIcon, targetSize);
      }
      catch
      {
        // Try next path.
      }
    }

    // 3. Embedded Win32 executable icon
    var exePath = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(exePath))
    {
      try
      {
        using var extracted = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        if (extracted is not null)
        {
          owned = true;
          return new System.Drawing.Icon(extracted, targetSize);
        }
      }
      catch
      {
        // Fall back to system default.
      }
    }

    owned = false;
    return System.Drawing.SystemIcons.Application;
  }

  private static BitmapFrame? TryDecodeWindowIconFrame()
  {
    var bytes = TryReadIconBytes();
    if (bytes is not null)
    {
      try
      {
        // Keep the MemoryStream backing the cached decoder alive so WPF's IconHelper
        // can inspect all multi-resolution frames for ICON_SMALL and ICON_BIG.
        var memory = new MemoryStream(bytes, writable: false);
        var decoder = new IconBitmapDecoder(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count > 0)
        {
          var frame = SelectBestFrame(decoder.Frames, 48);
          if (frame.CanFreeze)
            frame.Freeze();
          return frame;
        }
      }
      catch
      {
        // Fall through to executable fallback.
      }
    }

    var exePath = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(exePath))
    {
      try
      {
        using var extracted = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        if (extracted is not null)
        {
          var source = Imaging.CreateBitmapSourceFromHIcon(
            extracted.Handle,
            Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());
          var frame = BitmapFrame.Create(source);
          if (frame.CanFreeze)
            frame.Freeze();
          return frame;
        }
      }
      catch
      {
        // Ignore fallback failure.
      }
    }

    return null;
  }

  private static ImageSource? TryDecodeBrandImage()
  {
    var bytes = TryReadIconBytes();
    if (bytes is not null)
    {
      try
      {
        var memory = new MemoryStream(bytes, writable: false);
        var decoder = new IconBitmapDecoder(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count > 0)
        {
          var frame = SelectBestFrame(decoder.Frames, 128);
          if (frame.CanFreeze)
            frame.Freeze();
          return frame;
        }
      }
      catch
      {
        // Fall through to window icon.
      }
    }

    return TryGetWindowIcon();
  }

  private static byte[]? TryReadIconBytes()
  {
    try
    {
      var uri = new Uri(ResourceUriString, UriKind.Absolute);
      var streamInfo = System.Windows.Application.GetResourceStream(uri);
      if (streamInfo?.Stream is not null)
      {
        using var stream = streamInfo.Stream;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
      }
    }
    catch
    {
      // Fall through to disk paths.
    }

    foreach (var assetIcon in GetCandidateIconPaths())
    {
      if (!File.Exists(assetIcon))
        continue;

      try
      {
        return File.ReadAllBytes(assetIcon);
      }
      catch
      {
        // Try next path.
      }
    }

    return null;
  }

  private static BitmapFrame SelectBestFrame(IReadOnlyList<BitmapFrame> frames, int preferredSize)
  {
    return frames
      .OrderBy(f => f.PixelWidth < preferredSize ? 1 : 0)
      .ThenBy(f => Math.Abs(f.PixelWidth - preferredSize))
      .ThenByDescending(f => f.PixelWidth)
      .First();
  }

  private static string[] GetCandidateIconPaths()
  {
    return
    [
      Path.Combine(AppContext.BaseDirectory, "Assets", "tray.ico"),
      Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "tray.ico"),
      Path.Combine(Environment.CurrentDirectory, "Assets", "tray.ico"),
      Path.Combine(Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty) ?? string.Empty, "Assets", "tray.ico"),
    ];
  }
}
