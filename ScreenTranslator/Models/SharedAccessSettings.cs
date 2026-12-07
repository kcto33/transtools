namespace ScreenTranslator.Models;

public sealed class SharedAccessSettings
{
  public const string DefaultEndpoint = "https://transtools-kcto33.eastasia.cloudapp.azure.com";

  public bool Enabled { get; set; }
  public string Endpoint { get; set; } = DefaultEndpoint;
  public string? DeviceId { get; set; }
  public string? TokenProtected { get; set; }
  public string? PendingInviteHash { get; set; }
  public string? PendingEndpoint { get; set; }
  public string? PendingDeviceId { get; set; }
  public string? PendingTokenProtected { get; set; }
  public ProviderSettings? Youdao { get; set; }
  public SharedLookupPreset? Lookup { get; set; }
  public DateTimeOffset ConfigurationCheckedAt { get; set; }

  internal SharedAccessSettings Copy() => (SharedAccessSettings)MemberwiseClone();
}

public sealed class SharedLookupPreset
{
  public string Endpoint { get; set; } = LookupSettings.DefaultEndpoint;
  public string Model { get; set; } = LookupSettings.DefaultModel;
  public string? QuickModel { get; set; }
  public string SpeechModel { get; set; } = LookupSettings.DefaultSpeechModel;
}
