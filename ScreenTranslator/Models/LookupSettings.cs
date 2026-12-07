namespace ScreenTranslator.Models;

public sealed class LookupSettings
{
  public const string DefaultHotkey = "Ctrl+Alt+Q";
  public const string DefaultVoiceHotkey = "Ctrl+Alt+M";
  public const string DefaultEndpoint = "https://dashscope.aliyuncs.com/compatible-mode/v1";
  public const string DefaultModel = "qwen3.8-flash";
  public const string DefaultSpeechModel = "qwen3-asr-flash";
  public const string DefaultCurrency = "USD";

  public string Hotkey { get; set; } = DefaultHotkey;
  public string VoiceHotkey { get; set; } = DefaultVoiceHotkey;
  public string Endpoint { get; set; } = DefaultEndpoint;
  public string Model { get; set; } = DefaultModel;
  public string? QuickModel { get; set; }
  public string SpeechModel { get; set; } = DefaultSpeechModel;
  public string? KeyProtected { get; set; }
  public string? FontFamily { get; set; }
  public double FontSize { get; set; } = 14;
  public double Padding { get; set; } = 10;
  public double MaxWidth { get; set; } = 350;
  public string PreferredCurrency { get; set; } = DefaultCurrency;
  public string? PendingCurrency { get; set; }
  public int PendingCurrencyCount { get; set; }

  // Only a request-scoped copy receives a temporary key; it is never saved to settings.
  internal string? TemporaryApiKey { get; private set; }

  internal LookupSettings WithSharedCredentials(SharedLookupPreset preset, string? key)
  {
    var copy = (LookupSettings)MemberwiseClone();
    copy.Endpoint = preset.Endpoint;
    copy.Model = preset.Model;
    copy.QuickModel = preset.QuickModel;
    copy.SpeechModel = preset.SpeechModel;
    copy.KeyProtected = null;
    copy.TemporaryApiKey = key;
    return copy;
  }

  internal static string GetHotkey(string? value, string fallback)
  {
    return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
  }
}
