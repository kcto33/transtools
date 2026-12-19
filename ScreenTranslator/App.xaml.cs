using System.Windows;
using ScreenTranslator.Models;
using ScreenTranslator.Services;

namespace ScreenTranslator;

public partial class App : System.Windows.Application
{
  private const int PasteHistoryHotkeyId = 0xBEEE;
  private const int ScreenshotHotkeyId = 0xBEED;
  private const int FloatingNoteHotkeyId = 0xBEEC;
  private const int LookupHotkeyId = 0xBEEB;
  private const int LookupVoiceHotkeyId = 0xBEEA;
  private const int PinClickThroughHotkeyId = 0xBEE9;

  private bool _hotkeysSuppressed;
  private readonly CancellationTokenSource _startupWarmupCts = new();
  private Services.SettingsService? _settings;
  private Services.TrayService? _tray;
  private Services.ProxyStatusTrayService? _proxyStatusTray;
  private Services.HotkeyService? _hotkeys;
  private SelectedTextPrefetchService? _selectedTextPrefetch;
  private Services.SelectionFlowController? _flow;
  private Services.ClipboardHistoryService? _clipboardHistory;
  private Services.PasteHistoryController? _pasteHistory;
  private Services.ScreenshotController? _screenshotController;
  private Services.FloatingNoteController? _floatingNotes;
  private LookupLatencyTracker? _lookupLatency;
  private LookupController? _lookup;
  private AppUpdateService? _updates;
  private Version? _notifiedUpdateVersion;

  static App()
  {
    Services.DpiAwarenessService.TryEnablePerMonitorV2();
  }

  protected override void OnStartup(StartupEventArgs e)
  {
    base.OnStartup(e);

    ShutdownMode = ShutdownMode.OnExplicitShutdown;

    var settingsPath = e.Args is ["--settings-file", var path] ? path : null;
    _settings = new Services.SettingsService(settingsPath);
    _settings.Load();

    // Initialize localization
    Services.LocalizationService.Instance.Initialize(_settings.Settings.Language);
    _updates = new AppUpdateService();
    _updates.StatusChanged += OnUpdateStatusChanged;

    _clipboardHistory = new Services.ClipboardHistoryService(_settings.Settings.ClipboardHistoryMaxItems);
    _pasteHistory = new Services.PasteHistoryController(_settings, _clipboardHistory);
    _screenshotController = new Services.ScreenshotController(_settings.Settings, _settings.SharedAccess);
    _floatingNotes = new Services.FloatingNoteController(_settings);

    _lookupLatency = LookupLatencyTracker.ForSettingsPath(_settings.SettingsPath);
    _flow = new Services.SelectionFlowController(
      _settings, _clipboardHistory, ApplyHotkey, ApplyPasteHistoryHotkey, ApplyScreenshotHotkey, ApplyFloatingNoteHotkey,
      UpdateClipboardHistoryMaxItems, SuspendHotkeys, ResumeHotkeys,
      hotkey => ApplyHotkey(hotkey, LookupHotkeyId),
      hotkey => ApplyHotkey(hotkey, LookupVoiceHotkeyId),
      _lookupLatency, _updates,
      hotkey => ApplyHotkey(hotkey, PinClickThroughHotkeyId),
      ApplyProxyStatusSettings);

    _tray = new Services.TrayService(_settings);
    _lookup = new LookupController(_settings, _clipboardHistory, _screenshotController, _tray.ShowStatus, _lookupLatency);
    _screenshotController.SetExternalActions(
      onTranslateImageRequested: (image, bounds) => _ = _flow.TranslateImageAsync(image, bounds),
      onLookupImageRequested: (image, bounds) => _ = _lookup.StartWithImageAsync(image, bounds),
      onTranslateTextRequested: (text, bounds) => _ = _flow.TranslateTextAsync(text, bounds),
      onLookupTextRequested: (text, bounds) => _ = _lookup.StartWithTextAsync(text, bounds));
    _tray.StartSelectionRequested += async (_, _) => await _flow.StartSelectionOrTranslateSelectedTextAsync();
    _tray.StartLookupRequested += async (_, _) => await _lookup.StartAsync(preferText: false);
    _tray.ShowPasteHistoryRequested += (_, _) => _pasteHistory.ShowOrClose();
    _tray.ShowFloatingNoteRequested += (_, _) => _floatingNotes?.CreateNewNote();
    _tray.StartScreenshotRequested += async (_, _) =>
    {
      if (_screenshotController is not null)
      {
        await _screenshotController.StartScreenshotAsync();
      }
    };
    _tray.GetClickThroughPinCount = () => _screenshotController?.ClickThroughPinCount ?? 0;
    _tray.PinFromClipboardRequested += (_, _) =>
    {
      if (_screenshotController is not null && !_screenshotController.PinFromClipboard())
      {
        _tray.ShowStatus(LocalizationService.GetString("Tray_Status_ClipboardNoImage", "No image in clipboard to pin."));
      }
    };
    _tray.RestoreClickThroughPinsRequested += (_, _) =>
    {
      if (_screenshotController is not null)
      {
        var restored = _screenshotController.RestoreClickThroughPins();
        if (restored > 0)
        {
          _tray.ShowStatus(string.Format(
            LocalizationService.GetString("Tray_Status_ClickThroughRestored", "Restored {0} click-through pin(s)."),
            restored));
        }
      }
    };
    _tray.ExitRequested += (_, _) => Shutdown();
    _tray.ShowSettingsRequested += (_, _) => _flow.ShowSettings();
    _tray.CheckForUpdatesRequested += async (_, _) =>
    {
      _flow.ShowUpdates();
      try
      {
        await _updates.CheckAsync(_startupWarmupCts.Token);
      }
      catch (OperationCanceledException)
      {
        // The application is exiting.
      }
    };
    _tray.ToggleAutoStartRequested += (_, _) => _tray.ToggleAutoStart();
    _tray.ToggleHotkeysRequested += (_, _) => ToggleHotkeysSuppression();
    _tray.SetHotkeysEnabled(true);
    _tray.Initialize();

    _proxyStatusTray = new Services.ProxyStatusTrayService(Dispatcher, _settings.Settings.ProxyStatus);
    _proxyStatusTray.ShowSettingsRequested += (_, _) => _flow.ShowSettings();
    _proxyStatusTray.Start();

    _hotkeys = new Services.HotkeyService();
    _hotkeys.HotkeyPressedById += async (_, id) =>
    {
      if (id == Services.HotkeyService.DefaultHotkeyId)
        await _flow.StartSelectionOrTranslateSelectedTextAsync();
      else if (id == PasteHistoryHotkeyId)
        _pasteHistory.ShowOrClose();
      else if (id == ScreenshotHotkeyId && _screenshotController is not null)
        await _screenshotController.StartScreenshotAsync();
      else if (id == FloatingNoteHotkeyId)
        _floatingNotes?.CreateNewNote();
      else if (id == LookupHotkeyId)
        await _lookup.StartAsync();
      else if (id == LookupVoiceHotkeyId)
      {
        var hotkey = LookupSettings.GetHotkey(_settings.Settings.Lookup.VoiceHotkey, LookupSettings.DefaultVoiceHotkey);
        await _lookup.StartVoiceAsync(HotkeyService.GetHeldKeyCheck(hotkey));
      }
      else if (id == PinClickThroughHotkeyId)
      {
        _screenshotController?.ToggleAllPinClickThrough();
      }
    };
    TryRegisterStartupHotkeys();
    _selectedTextPrefetch = SelectedTextPrefetchService.TryStart(() =>
    [
      _settings.Settings.Hotkey,
      LookupSettings.GetHotkey(_settings.Settings.Lookup.Hotkey, LookupSettings.DefaultHotkey),
    ]);
    _ = Services.StartupWarmupService.RunAsync(Dispatcher, _settings.Settings, _startupWarmupCts.Token);
    _ = _settings.SharedAccess.RunBackgroundRefreshAsync(_startupWarmupCts.Token);
    _ = _updates.RunAutomaticChecksAsync(() => _settings.Settings.CheckForUpdatesAutomatically, _startupWarmupCts.Token);
  }

  protected override void OnExit(ExitEventArgs e)
  {
    _startupWarmupCts.Cancel();
    if (_updates is not null)
    {
      _updates.StatusChanged -= OnUpdateStatusChanged;
      _updates.Dispose();
    }
    _startupWarmupCts.Dispose();
    _lookup?.Dispose();
    _selectedTextPrefetch?.Dispose();
    _hotkeys?.Dispose();
    _proxyStatusTray?.Dispose();
    _tray?.Dispose();
    _pasteHistory?.Dispose();
    _clipboardHistory?.Dispose();
    _screenshotController?.CloseAllPinWindows();
    _floatingNotes?.Dispose();
    Services.RapidOcrEngineService.Shared.Dispose();
    base.OnExit(e);
  }

  private void OnUpdateStatusChanged(object? sender, EventArgs e)
  {
    if (Dispatcher.HasShutdownStarted)
      return;

    _ = Dispatcher.InvokeAsync(() =>
    {
      var status = _updates?.Status;
      if (status is { Phase: AppUpdatePhase.Available, ErrorKey: null, Release: { } release } &&
          _notifiedUpdateVersion != release.Version)
      {
        _notifiedUpdateVersion = release.Version;
        _tray?.ShowUpdateAvailable(release.Version.ToString());
      }
    });
  }

  private void TryRegisterStartupHotkeys()
  {
    if (_hotkeysSuppressed)
    {
      _hotkeys?.UnregisterAll();
      return;
    }

    var hotkey = _settings?.Settings.Hotkey;
    try
    {
      _hotkeys?.RegisterHotkey(hotkey, Services.HotkeyService.DefaultHotkeyId);
    }
    catch (Exception ex)
    {
      try { _hotkeys?.RegisterHotkey("Ctrl+Alt+T", Services.HotkeyService.DefaultHotkeyId); } catch { }
      System.Windows.MessageBox.Show($"Hotkey registration failed: {ex.Message}", "transtools");
    }

    var pasteHotkey = _settings?.Settings.PasteHistoryHotkey;
    try
    {
      _hotkeys?.RegisterHotkey(pasteHotkey, PasteHistoryHotkeyId);
    }
    catch (Exception ex)
    {
      try { _hotkeys?.RegisterHotkey("Ctrl+Shift+V", PasteHistoryHotkeyId); } catch { }
      System.Windows.MessageBox.Show($"Paste history hotkey registration failed: {ex.Message}", "transtools");
    }

    var screenshotHotkey = _settings?.Settings.ScreenshotHotkey;
    try
    {
      _hotkeys?.RegisterHotkey(screenshotHotkey, ScreenshotHotkeyId);
    }
    catch (Exception ex)
    {
      try { _hotkeys?.RegisterHotkey("Ctrl+Alt+S", ScreenshotHotkeyId); } catch { }
      System.Windows.MessageBox.Show($"Screenshot hotkey registration failed: {ex.Message}", "transtools");
    }

    var floatingNoteHotkey = _settings?.Settings.FloatingNoteHotkey;
    try
    {
      _hotkeys?.RegisterHotkey(floatingNoteHotkey, FloatingNoteHotkeyId);
    }
    catch (Exception ex)
    {
      try { _hotkeys?.RegisterHotkey("Ctrl+Alt+N", FloatingNoteHotkeyId); } catch { }
      System.Windows.MessageBox.Show($"Floating note hotkey registration failed: {ex.Message}", "transtools");
    }

    var pinClickThroughHotkey = string.IsNullOrWhiteSpace(_settings?.Settings.PinClickThroughHotkey)
      ? "Ctrl+Alt+P"
      : _settings!.Settings.PinClickThroughHotkey;
    if (ApplyHotkey(pinClickThroughHotkey, PinClickThroughHotkeyId) is not null)
    {
      _tray?.ShowStatus(string.Format(LocalizationService.S("Lookup_HotkeyUnavailable"), pinClickThroughHotkey));
    }

    if (_settings is not null)
    {
      var lookup = _settings.Settings.Lookup;
      RegisterLookupHotkey(LookupSettings.GetHotkey(lookup.Hotkey, LookupSettings.DefaultHotkey), LookupHotkeyId);
      RegisterLookupHotkey(LookupSettings.GetHotkey(lookup.VoiceHotkey, LookupSettings.DefaultVoiceHotkey), LookupVoiceHotkeyId);
    }
  }

  private void RegisterLookupHotkey(string hotkey, int id)
  {
    if (ApplyHotkey(hotkey, id) is not null)
      _tray?.ShowStatus(string.Format(LocalizationService.S("Lookup_HotkeyUnavailable"), hotkey));
  }

  private string? ApplyHotkey(string hotkey)
  {
    return ApplyHotkey(hotkey, Services.HotkeyService.DefaultHotkeyId);
  }

  private string? ApplyPasteHistoryHotkey(string hotkey)
  {
    return ApplyHotkey(hotkey, PasteHistoryHotkeyId);
  }

  private string? ApplyScreenshotHotkey(string hotkey)
  {
    return ApplyHotkey(hotkey, ScreenshotHotkeyId);
  }

  private string? ApplyFloatingNoteHotkey(string hotkey)
  {
    return ApplyHotkey(hotkey, FloatingNoteHotkeyId);
  }

  private string? ApplyHotkey(string hotkey, int id)
  {
    if (_hotkeys is null)
      return "Hotkey service is not initialized.";

    try
    {
      _hotkeys.RegisterHotkey(hotkey, id);
      if (_hotkeysSuppressed)
      {
        _hotkeys.Unregister(id);
      }

      return null;
    }
    catch (Exception ex)
    {
      return ex.Message;
    }
  }

  private void UpdateClipboardHistoryMaxItems(int maxItems)
  {
    _clipboardHistory?.UpdateMaxItems(maxItems);
  }

  private void ApplyProxyStatusSettings(ProxyStatusSettings settings)
  {
    _proxyStatusTray?.ApplySettings(settings);
  }

  private void SuspendHotkeys()
  {
    _hotkeys?.UnregisterAll();
  }

  private void ResumeHotkeys()
  {
    if (_hotkeysSuppressed)
      return;

    TryRegisterStartupHotkeys();
  }

  private void ToggleHotkeysSuppression()
  {
    _hotkeysSuppressed = !_hotkeysSuppressed;
    _tray?.SetHotkeysEnabled(!_hotkeysSuppressed);
    _tray?.ShowStatus(Services.LocalizationService.GetString(
      _hotkeysSuppressed ? "Tray_Status_HotkeysDisabled" : "Tray_Status_HotkeysEnabled",
      _hotkeysSuppressed ? "Hotkeys disabled" : "Hotkeys enabled"));

    if (_hotkeysSuppressed)
    {
      SuspendHotkeys();
      return;
    }

    ResumeHotkeys();
  }
}
