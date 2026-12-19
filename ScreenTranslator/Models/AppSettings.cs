using System.Text.Json.Serialization;

namespace ScreenTranslator.Models;

public sealed class AppSettings
{
  public string ActiveProviderId { get; set; } = "mock";
  public string DefaultFrom { get; set; } = "en";
  public string DefaultTo { get; set; } = "zh-Hans";
  public string Hotkey { get; set; } = "Ctrl+Alt+T";
  public string PasteHistoryHotkey { get; set; } = "Ctrl+Shift+V";
  public string ScreenshotHotkey { get; set; } = "Ctrl+Alt+S";
  public string PinClickThroughHotkey { get; set; } = "Ctrl+Alt+P";
  public string FloatingNoteHotkey { get; set; } = "Ctrl+Alt+N";
  public int ClipboardHistoryMaxItems { get; set; } = 3;
  public bool AutoStart { get; set; } = false;
  public bool CheckForUpdatesAutomatically { get; set; } = true;
  
  // UI Language (zh-CN, en)
  public string Language { get; set; } = "";

  // Screenshot settings
  public bool ScreenshotAutoCopy { get; set; } = true;
  public bool ScreenshotAutoSave { get; set; } = false;
  public string ScreenshotSavePath { get; set; } = "";
  public string ScreenshotFileNameFormat { get; set; } = "Screenshot_{0:yyyyMMdd_HHmmss}";
  public LongScreenshotSettings LongScreenshot { get; set; } = new();

  public Dictionary<string, ProviderSettings> Providers { get; set; } = new();

  // Bubble appearance settings
  public BubbleSettings Bubble { get; set; } = new();

  // Paste history window appearance settings
  public BubbleSettings PasteHistoryBubble { get; set; } = new();

  public List<BubbleSkin> CustomBubbleSkins { get; set; } = new();

  public FloatingNoteSettings FloatingNotes { get; set; } = new();
  public LookupSettings Lookup { get; set; } = new();
  public SharedAccessSettings SharedAccess { get; set; } = new();
  public ProxyStatusSettings ProxyStatus { get; set; } = new();
}

public sealed class ProviderSettings
{
  // DPAPI-protected secret (base64) for the provider.
  public string? KeyProtected { get; set; }

  // Some providers (e.g. Youdao) use an app id/key + app secret.
  public string? AppId { get; set; }
  public string? AppSecretProtected { get; set; }

  public string? Endpoint { get; set; }
  public string? Region { get; set; }
  public string? Domain { get; set; }
  public bool? RejectFallback { get; set; }
}

public sealed class BubbleSettings
{
  public string BackgroundColor { get; set; } = "#F7F7F5";
  public string TextColor { get; set; } = "#111111";
  public string BorderColor { get; set; } = "#22000000";
  public string FontFamily { get; set; } = "Segoe UI";
  public double FontSize { get; set; } = 14;
  public double CornerRadius { get; set; } = 8;
  public double Padding { get; set; } = 12;
  public double MaxWidthRatio { get; set; } = 0.45;
  public string? BackgroundImageBase64 { get; set; }
  public double BackgroundImageOpacity { get; set; } = 1;
}

public sealed class LongScreenshotSettings
{
  public int WheelNotchesPerStep { get; set; } = 3;
  public int FrameIntervalMs { get; set; } = 300;
  public int MaxFrames { get; set; } = 120;
  public int MaxTotalHeightPx { get; set; } = 50000;
  public double NoChangeDiffThresholdPercent { get; set; } = 1.2;
  public int NoChangeConsecutiveCount { get; set; } = 3;
}

public sealed class FloatingNoteSettings
{
  public string SaveDirectory { get; set; } = "";
  public string DefaultColor { get; set; } = "#FFF7CF";
  public double DefaultWidth { get; set; } = 306;
  public double DefaultHeight { get; set; } = 430;
  [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
  public double LastLeft { get; set; } = double.NaN;
  [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
  public double LastTop { get; set; } = double.NaN;
}
