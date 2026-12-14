using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Interop;
using ScreenTranslator.Services;
using ScreenTranslator.Translation;
using ScreenTranslator.Windows;

using Xunit;

using DrawingPoint = System.Drawing.Point;
using WinRect = System.Drawing.Rectangle;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace ScreenTranslator.Tests;

public sealed class V18EnhancementsTests
{
  [Fact]
  public void TranslationResultCache_EnforcesLruEvictionAndMaxLengthCap()
  {
    var cache = new TranslationResultCache(capacity: 2, maxTextLength: 64);

    cache.Set("youdao", "auto", "zh-Hans", "alpha", "阿尔法");
    cache.Set("youdao", "auto", "zh-Hans", "beta", "贝塔");
    Assert.Equal(2, cache.Count);

    // Touch "alpha" so "beta" becomes least-recently-used.
    Assert.True(cache.TryGet("YOUDAO", "AUTO", "zh-hans", "alpha", out var alpha));
    Assert.Equal("阿尔法", alpha);

    // Adding "gamma" evicts "beta", keeps "alpha".
    cache.Set("youdao", "auto", "zh-Hans", "gamma", "伽马");
    Assert.Equal(2, cache.Count);
    Assert.True(cache.TryGet("youdao", "auto", "zh-Hans", "alpha", out _));
    Assert.False(cache.TryGet("youdao", "auto", "zh-Hans", "beta", out _));
    Assert.True(cache.TryGet("youdao", "auto", "zh-Hans", "gamma", out var gamma));
    Assert.Equal("伽马", gamma);

    // Oversized text is never stored.
    var oversized = new string('x', 80);
    cache.Set("youdao", "auto", "zh-Hans", oversized, "too-long");
    Assert.False(cache.TryGet("youdao", "auto", "zh-Hans", oversized, out _));
  }

  [Fact]
  public async Task TranslationService_CachesRepeatedTranslations_AvoidingDuplicateProviderCalls()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), "transtools-v18-cache-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
      var settings = new SettingsService(Path.Combine(tempDir, "settings.json"));
      var calls = 0;
      var service = new TranslationService(
        settings,
        () => new CountingProvider("youdao", text =>
        {
          Interlocked.Increment(ref calls);
          return $"译:{text}";
        }));

      var first = await service.TranslateAsync("Hello world", "en", "zh-Hans", CancellationToken.None);
      var second = await service.TranslateAsync("  Hello world  ", "EN", "zh-hans", CancellationToken.None);
      var differentTarget = await service.TranslateAsync("Hello world", "en", "ja", CancellationToken.None);

      Assert.Equal("译:Hello world", first);
      Assert.Equal("译:Hello world", second);
      Assert.Equal("译:Hello world", differentTarget);
      Assert.Equal(2, calls);
      Assert.Equal(2, service.CacheCount);

      service.ClearCache();
      Assert.Equal(0, service.CacheCount);
    }
    finally
    {
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  [Fact]
  public void WindowBoundsDetector_HitTestWindow_ReturnsFrontMostContainingWindow()
  {
    var front = new WinRect(200, 150, 400, 300);
    var back = new WinRect(0, 0, 1920, 1080);
    var side = new WinRect(1200, 100, 500, 500);
    IReadOnlyList<WinRect> zOrder = [front, side, back];

    Assert.Equal(front, WindowBoundsDetector.HitTestWindow(zOrder, new DrawingPoint(300, 250)));
    Assert.Equal(side, WindowBoundsDetector.HitTestWindow(zOrder, new DrawingPoint(1300, 200)));
    Assert.Equal(back, WindowBoundsDetector.HitTestWindow(zOrder, new DrawingPoint(50, 50)));
    Assert.Null(WindowBoundsDetector.HitTestWindow(zOrder, new DrawingPoint(2500, 50)));
    Assert.Null(WindowBoundsDetector.HitTestWindow([], new DrawingPoint(100, 100)));
  }

  [Fact]
  public void ScreenshotOverlayWindow_TrySampleLoupe_SamplesCenterColorAndHandlesEdgesSafely()
  {
    var bmp = new WriteableBitmap(32, 32, 96, 96, PixelFormats.Bgr32, null);
    var pixels = new byte[32 * 32 * 4];
    for (var y = 0; y < 32; y++)
    {
      for (var x = 0; x < 32; x++)
      {
        var idx = ((y * 32) + x) * 4;
        pixels[idx + 0] = 0x33; // B
        pixels[idx + 1] = 0x66; // G
        pixels[idx + 2] = 0x99; // R
        pixels[idx + 3] = 0xFF;
      }
    }

    // Paint distinct pixel at (10, 12): RGB(0x12, 0xAB, 0xEF) -> BGR(0xEF, 0xAB, 0x12)
    var targetIdx = ((12 * 32) + 10) * 4;
    pixels[targetIdx + 0] = 0xEF;
    pixels[targetIdx + 1] = 0xAB;
    pixels[targetIdx + 2] = 0x12;
    bmp.WritePixels(new Int32Rect(0, 0, 32, 32), pixels, 32 * 4, 0);
    bmp.Freeze();

    var buffer = new byte[11 * 11 * 4];
    var ok = ScreenshotOverlayWindow.TrySampleLoupe(
      bmp,
      new DrawingPoint(100, 200),
      new DrawingPoint(110, 212),
      gridSize: 11,
      buffer,
      out var color);

    Assert.True(ok);
    Assert.Equal(WpfColor.FromRgb(0x12, 0xAB, 0xEF), color);
    Assert.Equal("#12ABEF", ScreenshotOverlayWindow.FormatColorHex(color));
    Assert.Equal("RGB(18, 171, 239)", ScreenshotOverlayWindow.FormatColorRgb(color));

    // Edge pixel (0, 0) should succeed cleanly without throwing out-of-bounds.
    var edgeOk = ScreenshotOverlayWindow.TrySampleLoupe(
      bmp,
      new DrawingPoint(100, 200),
      new DrawingPoint(100, 200),
      gridSize: 11,
      buffer,
      out var edgeColor);
    Assert.True(edgeOk);
    Assert.Equal("#996633", ScreenshotOverlayWindow.FormatColorHex(edgeColor));
  }

  [Fact]
  public void ScreenshotOverlayWindow_CalculateLoupePosition_FlipsAwayFromRightAndBottomEdges()
  {
    var loupeSize = new WpfSize(136, 186);
    var overlaySize = new WpfSize(1000, 600);

    var normal = ScreenshotOverlayWindow.CalculateLoupePosition(new WpfPoint(200, 150), loupeSize, overlaySize);
    Assert.Equal(218, normal.X);
    Assert.Equal(168, normal.Y);

    var nearCorner = ScreenshotOverlayWindow.CalculateLoupePosition(new WpfPoint(950, 560), loupeSize, overlaySize);
    Assert.True(nearCorner.X < 950 - loupeSize.Width);
    Assert.True(nearCorner.Y < 560 - loupeSize.Height);
    Assert.True(nearCorner.X >= 8 && nearCorner.Y >= 8);
  }

  [Fact]
  public void PinWindow_ClickThrough_TogglesExStyleAndOpacityCleanly()
  {
    var baseStyle = NativeMethods.WS_EX_TOOLWINDOW;
    var enabledStyle = PinWindow.ApplyClickThroughExStyle(baseStyle, enabled: true);
    Assert.NotEqual(0, enabledStyle & NativeMethods.WS_EX_TRANSPARENT);
    Assert.NotEqual(0, enabledStyle & NativeMethods.WS_EX_TOOLWINDOW);

    var disabledStyle = PinWindow.ApplyClickThroughExStyle(enabledStyle, enabled: false);
    Assert.Equal(0, disabledStyle & NativeMethods.WS_EX_TRANSPARENT);
    Assert.NotEqual(0, disabledStyle & NativeMethods.WS_EX_TOOLWINDOW);

    WpfTestThread.Run(() =>
    {
      var addedAccent = false;
      if (!System.Windows.Application.Current.Resources.Contains("AccentBrush"))
      {
        System.Windows.Application.Current.Resources["AccentBrush"] = System.Windows.Media.Brushes.DeepSkyBlue;
        addedAccent = true;
      }

      var pin = new PinWindow();
      var events = new List<bool>();
      pin.ClickThroughChanged += (_, state) => events.Add(state);
      try
      {
        var bmp = new WriteableBitmap(160, 100, 96, 96, PixelFormats.Bgr32, null);
        bmp.Freeze();
        pin.SetImage(bmp);
        pin.Show();

        Assert.False(pin.IsClickThrough);
        Assert.Equal(1.0, pin.Opacity, precision: 2);

        pin.SetClickThrough(true);
        Assert.True(pin.IsClickThrough);
        Assert.Equal(0.70, pin.Opacity, precision: 2);

        pin.SetClickThrough(false);
        Assert.False(pin.IsClickThrough);
        Assert.Equal(1.0, pin.Opacity, precision: 2);
        Assert.Equal([true, false], events);
      }
      finally
      {
        pin.Close();
        if (addedAccent)
        {
          System.Windows.Application.Current.Resources.Remove("AccentBrush");
        }
      }
    });
  }

  [Fact]
  public void ScreenshotController_ClipboardPinHelpers_ClampToWorkAreaAndDetachBitmap()
  {
    var work = new WinRect(2560, 0, 1920, 1040);
    var region = ScreenshotController.CalculateClipboardPinRegion(400, 300, new DrawingPoint(4450, 980), work);
    Assert.True(region.Left >= work.Left && region.Right <= work.Right);
    Assert.True(region.Top >= work.Top && region.Bottom <= work.Bottom);

    var src = new WriteableBitmap(16, 12, 96, 96, PixelFormats.Bgr32, null);
    src.Freeze();
    var detached = ScreenshotController.CreateDetachedBitmapCopy(src);
    Assert.True(detached.IsFrozen);
    Assert.Equal(16, detached.PixelWidth);
    Assert.Equal(12, detached.PixelHeight);
  }

  [Fact]
  public void V18UiAndLocalizationKeys_ArePresentInBothDictionaries()
  {
    var overlayXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "ScreenshotOverlayWindow.xaml"));
    Assert.Contains("x:Name=\"BtnTranslate\"", overlayXaml);
    Assert.Contains("x:Name=\"CursorLoupePanel\"", overlayXaml);
    Assert.Contains("x:Name=\"LoupeImage\"", overlayXaml);
    Assert.Contains("x:Name=\"LoupeHexText\"", overlayXaml);

    var pinXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "PinWindow.xaml"));
    Assert.Contains("x:Name=\"ClickThroughMenuItem\"", pinXaml);

    var settingsXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "SettingsWindow.xaml"));
    Assert.Contains("x:Name=\"PinClickThroughHotkeyText\"", settingsXaml);

    Assert.Equal("Ctrl+Alt+P", new ScreenTranslator.Models.AppSettings().PinClickThroughHotkey);
    Assert.False(ScreenshotController.ShouldRestoreOnGlobalToggle([false, false]));
    Assert.True(ScreenshotController.ShouldRestoreOnGlobalToggle([false, true]));
    Assert.True(ScreenshotController.ShouldRestoreOnGlobalToggle([true]));

    var zhXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Resources", "Strings.zh-CN.xaml"));
    var enXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Resources", "Strings.en.xaml"));
    string[] requiredKeys =
    [
      "TrayMenu_PinClipboard",
      "TrayMenu_RestoreClickThrough",
      "Tray_Status_ClipboardNoImage",
      "Tray_Status_ClickThroughRestored",
      "PinMenu_ClickThrough",
      "PinStatus_ClickThroughOn",
      "PinStatus_ClickThroughOff",
      "Settings_HotkeyPinClickThrough",
      "Msg_PinClickThroughHotkeyApplyFailed",
      "Screenshot_Tooltip_Translate",
      "Screenshot_Loupe_Hint",
      "Screenshot_Status_ColorCopied",
    ];

    foreach (var key in requiredKeys)
    {
      Assert.Contains($"x:Key=\"{key}\"", zhXaml, StringComparison.Ordinal);
      Assert.Contains($"x:Key=\"{key}\"", enXaml, StringComparison.Ordinal);
    }
  }

  private static string GetSourceFilePath(params string[] relativeParts)
  {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
      var candidate = Path.Combine([directory.FullName, .. relativeParts]);
      if (File.Exists(candidate))
      {
        return candidate;
      }

      directory = directory.Parent;
    }

    throw new FileNotFoundException($"Could not find source file: {Path.Combine(relativeParts)}");
  }

  private sealed class CountingProvider(string id, Func<string, string> translate) : ITranslationProvider
  {
    public string Id => id;
    public string DisplayName => id;
    public Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct) =>
      Task.FromResult(translate(text));
  }
}
