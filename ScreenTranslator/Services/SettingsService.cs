using System.IO;
using System.Text.Json;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public sealed class SettingsService
{
  private const string AppFolderName = "transtools";
  private const string LegacyAppFolderName = "ScreenTranslator";
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
  };

  public AppSettings Settings { get; private set; } = new();

  public string SettingsPath { get; }
  internal SharedAccessService SharedAccess { get; }
  private string? LegacySettingsPath { get; }

  public SettingsService() : this(null)
  {
  }

  internal SettingsService(string? settingsPath)
  {
    SharedAccess = new SharedAccessService(this);
    if (!string.IsNullOrWhiteSpace(settingsPath))
    {
      SettingsPath = Path.GetFullPath(settingsPath);
      return;
    }

    var appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    SettingsPath = Path.Combine(appDataPath, AppFolderName, "settings.json");
    LegacySettingsPath = Path.Combine(appDataPath, LegacyAppFolderName, "settings.json");
  }

  public void Load()
  {
    try
    {
      var sourcePath = ResolveLoadPath();
      if (sourcePath is null)
      {
        Save();
        return;
      }

      var json = File.ReadAllText(sourcePath);
      var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
      if (loaded is not null)
        Settings = loaded;

      Settings.Providers ??= new();
      Settings.LongScreenshot ??= new();
      Settings.FloatingNotes ??= new();
      Settings.Lookup ??= new();
      Settings.SharedAccess ??= new();
      Settings.ProxyStatus ??= new();
      ReserveLookupHotkeys();
    }
    catch
    {
      // If settings are corrupted, fall back to defaults.
      Settings = new();
    }
  }

  public void Save()
  {
    try
    {
      var dir = Path.GetDirectoryName(SettingsPath)!;
      if (!Directory.Exists(dir))
        Directory.CreateDirectory(dir);

      var json = JsonSerializer.Serialize(Settings, JsonOptions);
      File.WriteAllText(SettingsPath, json);
    }
    catch
    {
      // Silently ignore save errors to avoid disrupting user experience.
    }
  }

  public async Task SaveForUpdateAsync(CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    var directory = Path.GetDirectoryName(SettingsPath)!;
    Directory.CreateDirectory(directory);
    var temporary = Path.Combine(directory, $"settings-update-{Guid.NewGuid():N}.tmp");
    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
    {
      await JsonSerializer.SerializeAsync(output, Settings, JsonOptions, ct);
      await output.FlushAsync(ct);
    }
    ct.ThrowIfCancellationRequested();
    // The previous settings stay intact until the entire replacement has been written successfully.
    File.Move(temporary, SettingsPath, overwrite: true);
  }

  public async Task SaveAsync(CancellationToken ct = default)
  {
    try
    {
      var dir = Path.GetDirectoryName(SettingsPath)!;
      if (!Directory.Exists(dir))
        Directory.CreateDirectory(dir);

      var json = JsonSerializer.Serialize(Settings, JsonOptions);
      await File.WriteAllTextAsync(SettingsPath, json, ct);
    }
    catch
    {
      // Silently ignore save errors.
    }
  }

  private string? ResolveLoadPath()
  {
    if (File.Exists(SettingsPath))
      return SettingsPath;

    if (LegacySettingsPath is not null && File.Exists(LegacySettingsPath))
      return LegacySettingsPath;

    return null;
  }

  private void ReserveLookupHotkeys()
  {
    var used = new[] { Settings.Hotkey, Settings.PasteHistoryHotkey, Settings.ScreenshotHotkey, Settings.FloatingNoteHotkey };
    Settings.Lookup.Hotkey = FindDefault(Settings.Lookup.Hotkey, LookupSettings.DefaultHotkey, "Q");
    Settings.Lookup.VoiceHotkey = FindDefault(Settings.Lookup.VoiceHotkey, LookupSettings.DefaultVoiceHotkey, "M");

    string FindDefault(string? configured, string defaultValue, string key)
    {
      var value = LookupSettings.GetHotkey(configured, defaultValue);
      if (!HotkeyService.AreEquivalent(value, defaultValue) || !used.Any(h => HotkeyService.AreEquivalent(h, value)))
        return value;

      return new[] { $"Ctrl+Shift+{key}", $"Alt+Shift+{key}", $"Ctrl+Alt+Shift+{key}", $"Win+Alt+{key}" }
        .First(candidate => !used.Any(h => HotkeyService.AreEquivalent(h, candidate)));
    }
  }
}
