using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using ScreenTranslator.Interop;
using ScreenTranslator.Windows;

namespace ScreenTranslator.Services;

public sealed class SelectionFlowController
{
  private readonly SettingsService _settings;
  private readonly TranslationService _translation;
  private readonly OcrService _ocr;
  private readonly Func<CancellationToken, Task<string?>> _tryCaptureSelectedTextAsync;
  private readonly Action _startOverlaySelection;
  private readonly Func<string, CancellationToken, Task> _showSelectedTextTranslationAsync;
  private readonly Func<string, string?>? _applyHotkey;
  private readonly Func<string, string?>? _applyPasteHistoryHotkey;
  private readonly Func<string, string?>? _applyScreenshotHotkey;
  private readonly Func<string, string?>? _applyFloatingNoteHotkey;
  private readonly Action<int>? _updateClipboardHistoryMaxItems;
  private readonly Action? _suspendHotkeys;
  private readonly Action? _resumeHotkeys;
  private readonly Func<string, string?>? _applyLookupHotkey;
  private readonly Func<string, string?>? _applyLookupVoiceHotkey;
  private readonly Func<string, string?>? _applyPinClickThroughHotkey;
  private readonly LookupLatencyTracker? _lookupLatency;
  private readonly AppUpdateService? _updates;
  private readonly Action<Models.ProxyStatusSettings>? _applyProxyStatusSettings;

  private OverlayWindow? _overlay;
  private BubbleWindow? _bubble;
  private SettingsWindow? _settingsWindow;
  private CancellationTokenSource? _cts;
  private bool _isStartingSelection;

  public SelectionFlowController(
    SettingsService settings,
    ClipboardHistoryService? clipboardHistory = null,
    Func<string, string?>? applyHotkey = null,
    Func<string, string?>? applyPasteHistoryHotkey = null,
    Func<string, string?>? applyScreenshotHotkey = null,
    Func<string, string?>? applyFloatingNoteHotkey = null,
    Action<int>? updateClipboardHistoryMaxItems = null,
    Action? suspendHotkeys = null,
    Action? resumeHotkeys = null,
    Func<string, string?>? applyLookupHotkey = null,
    Func<string, string?>? applyLookupVoiceHotkey = null)
    : this(
      settings, clipboardHistory, applyHotkey, applyPasteHistoryHotkey, applyScreenshotHotkey, applyFloatingNoteHotkey,
      updateClipboardHistoryMaxItems, suspendHotkeys, resumeHotkeys, applyLookupHotkey, applyLookupVoiceHotkey, null)
  {
  }

  internal SelectionFlowController(
    SettingsService settings,
    ClipboardHistoryService? clipboardHistory,
    Func<string, string?>? applyHotkey,
    Func<string, string?>? applyPasteHistoryHotkey,
    Func<string, string?>? applyScreenshotHotkey,
    Func<string, string?>? applyFloatingNoteHotkey,
    Action<int>? updateClipboardHistoryMaxItems,
    Action? suspendHotkeys,
    Action? resumeHotkeys,
    Func<string, string?>? applyLookupHotkey,
    Func<string, string?>? applyLookupVoiceHotkey,
    LookupLatencyTracker? lookupLatency,
    AppUpdateService? updates = null,
    Func<string, string?>? applyPinClickThroughHotkey = null,
    Action<Models.ProxyStatusSettings>? applyProxyStatusSettings = null)
    : this(
      settings,
      new TranslationService(settings),
      new OcrService(),
      new SelectedTextCaptureService(clipboardHistory),
      applyHotkey,
      applyPasteHistoryHotkey,
      applyScreenshotHotkey,
      applyFloatingNoteHotkey,
      updateClipboardHistoryMaxItems,
      suspendHotkeys,
      resumeHotkeys)
  {
    _applyLookupHotkey = applyLookupHotkey;
    _applyLookupVoiceHotkey = applyLookupVoiceHotkey;
    _applyPinClickThroughHotkey = applyPinClickThroughHotkey;
    _lookupLatency = lookupLatency;
    _updates = updates;
    _applyProxyStatusSettings = applyProxyStatusSettings;
  }

  internal SelectionFlowController(
    SettingsService settings,
    Func<CancellationToken, Task<string?>> tryCaptureSelectedTextAsync,
    Action startOverlaySelection,
    Func<string, CancellationToken, Task> showSelectedTextTranslationAsync)
    : this(
      settings,
      new TranslationService(settings),
      new OcrService(),
      tryCaptureSelectedTextAsync,
      startOverlaySelection,
      showSelectedTextTranslationAsync,
      null,
      null,
      null,
      null,
      null,
      null,
      null)
  {
  }

  private SelectionFlowController(
    SettingsService settings,
    TranslationService translation,
    OcrService ocr,
    SelectedTextCaptureService selectedTextCapture,
    Func<string, string?>? applyHotkey,
    Func<string, string?>? applyPasteHistoryHotkey,
    Func<string, string?>? applyScreenshotHotkey,
    Func<string, string?>? applyFloatingNoteHotkey,
    Action<int>? updateClipboardHistoryMaxItems,
    Action? suspendHotkeys,
    Action? resumeHotkeys)
    : this(
      settings,
      translation,
      ocr,
      selectedTextCapture.TryCaptureAsync,
      () => { },
      (_, _) => Task.CompletedTask,
      applyHotkey,
      applyPasteHistoryHotkey,
      applyScreenshotHotkey,
      applyFloatingNoteHotkey,
      updateClipboardHistoryMaxItems,
      suspendHotkeys,
      resumeHotkeys)
  {
    _startOverlaySelection = StartSelectionOverlay;
    _showSelectedTextTranslationAsync = ShowSelectedTextTranslationAsync;
  }

  private SelectionFlowController(
    SettingsService settings,
    TranslationService translation,
    OcrService ocr,
    Func<CancellationToken, Task<string?>> tryCaptureSelectedTextAsync,
    Action startOverlaySelection,
    Func<string, CancellationToken, Task> showSelectedTextTranslationAsync,
    Func<string, string?>? applyHotkey,
    Func<string, string?>? applyPasteHistoryHotkey,
    Func<string, string?>? applyScreenshotHotkey,
    Func<string, string?>? applyFloatingNoteHotkey,
    Action<int>? updateClipboardHistoryMaxItems,
    Action? suspendHotkeys,
    Action? resumeHotkeys)
  {
    _settings = settings;
    _translation = translation;
    _ocr = ocr;
    _tryCaptureSelectedTextAsync = tryCaptureSelectedTextAsync;
    _startOverlaySelection = startOverlaySelection;
    _showSelectedTextTranslationAsync = showSelectedTextTranslationAsync;
    _applyHotkey = applyHotkey;
    _applyPasteHistoryHotkey = applyPasteHistoryHotkey;
    _applyScreenshotHotkey = applyScreenshotHotkey;
    _applyFloatingNoteHotkey = applyFloatingNoteHotkey;
    _updateClipboardHistoryMaxItems = updateClipboardHistoryMaxItems;
    _suspendHotkeys = suspendHotkeys;
    _resumeHotkeys = resumeHotkeys;
  }

  public async Task StartSelectionOrTranslateSelectedTextAsync()
  {
    if (_overlay is not null || _isStartingSelection)
      return;

    _isStartingSelection = true;
    string? selectedText;
    try
    {
      selectedText = await _tryCaptureSelectedTextAsync(CancellationToken.None);
      if (string.IsNullOrWhiteSpace(selectedText))
      {
        _startOverlaySelection();
        return;
      }
    }
    finally
    {
      _isStartingSelection = false;
    }

    await _showSelectedTextTranslationAsync(selectedText, CancellationToken.None);
  }

  private void StartSelectionOverlay()
  {
    if (_overlay is not null)
      return;

    CancelInFlight();

    if (!NativeMethods.GetCursorPos(out var p))
      return;

    var screen = Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));

    _overlay = new OverlayWindow(screen);
    _overlay.SelectionCompleted += async (_, rectPx) =>
    {
      _overlay = null;
      await HandleSelectionAsync(screen, rectPx);
    };
    _overlay.SelectionCancelled += (_, _) => _overlay = null;

    _overlay.Show();
    _overlay.Activate();
  }

  public void ShowSettings()
  {
    System.Windows.Application.Current.Dispatcher.Invoke(() =>
    {
      try
      {
        if (_settingsWindow is null)
        {
          _settingsWindow = new SettingsWindow(
            _settings, _applyHotkey, _applyPasteHistoryHotkey, _applyScreenshotHotkey, _applyFloatingNoteHotkey,
            _updateClipboardHistoryMaxItems, _suspendHotkeys, _resumeHotkeys, _applyLookupHotkey, _applyLookupVoiceHotkey,
            _lookupLatency, _applyPinClickThroughHotkey, _applyProxyStatusSettings);
          if (_updates is not null)
            _settingsWindow.AttachUpdates(_updates);
          _settingsWindow.Closed += (_, _) => _settingsWindow = null;
          _settingsWindow.Show();
        }
        else
        {
          _settingsWindow.Activate();
        }
      }
      catch (Exception ex)
      {
        var errorPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "transtools_error.txt");
        System.IO.File.WriteAllText(errorPath, $"[{DateTime.Now}] Failed to open settings:\n{ex}");
        System.Windows.MessageBox.Show($"Error logged to: {errorPath}", "Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
      }
    });
  }

  public void ShowUpdates()
  {
    ShowSettings();
    _settingsWindow?.ShowUpdates();
  }

  private async Task HandleSelectionAsync(Screen screen, Rectangle rectPx)
  {
    if (rectPx.Width < 8 || rectPx.Height < 8)
      return;

    CancelInFlight();
    _cts = new CancellationTokenSource();
    var ct = _cts.Token;

    // Show bubble immediately with placeholder.
    _bubble?.Close();
    _bubble = new BubbleWindow(screen, _settings.Settings.Bubble, RetranslateBubbleTextAsync);
    _bubble.ShowPlaceholder(rectPx);
    var bubble = _bubble;

    var text = string.Empty;
    try
    {
      using var bmp = CaptureService.CaptureRegion(rectPx);
      text = await _ocr.RecognizeAsync(bmp, _settings.Settings.DefaultFrom, ct);
      var translated = await _translation.TranslateAsync(text, _settings.Settings.DefaultFrom, _settings.Settings.DefaultTo, ct);

      if (!ct.IsCancellationRequested)
      {
        if (bubble.IsVisible)
          bubble.SetTranslation(rectPx, translated, text, sourceLanguage: _settings.Settings.DefaultFrom, targetLanguage: _settings.Settings.DefaultTo);
      }
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      // ignore
    }
    catch (Exception ex)
    {
      if (!ct.IsCancellationRequested)
      {
        if (bubble.IsVisible)
        {
          var fullMessage = $"(failed) {ex.Message}";
          var displayMessage = fullMessage.Length <= 400 ? fullMessage : fullMessage[..400] + "...";
          bubble.SetTranslation(rectPx, displayMessage, text, fullMessage, _settings.Settings.DefaultFrom);
        }
      }
    }
  }

  public Task TranslateTextAsync(string text, Rectangle? anchorRectPx = null)
  {
    return ShowTextTranslationAsync(text, anchorRectPx, CancellationToken.None);
  }

  public Task TranslateImageAsync(BitmapSource image, Rectangle anchorRectPx) =>
    TranslateImageAsync(image, anchorRectPx, extractTextAsync: null);

  internal async Task TranslateImageAsync(
    BitmapSource image,
    Rectangle anchorRectPx,
    Func<BitmapSource, CancellationToken, Task<string>>? extractTextAsync)
  {
    if (image is null)
      return;

    CancelInFlight();
    _cts = new CancellationTokenSource();
    var ct = _cts.Token;

    var screen = Screen.FromRectangle(anchorRectPx);
    _bubble?.Close();
    _bubble = new BubbleWindow(screen, _settings.Settings.Bubble, RetranslateBubbleTextAsync);
    _bubble.ShowPlaceholder(
      anchorRectPx,
      LocalizationService.GetString("Screenshot_Status_OcrRunning", "Extracting text..."));
    var bubble = _bubble;

    var text = string.Empty;
    try
    {
      text = extractTextAsync is not null
        ? await extractTextAsync(image, ct)
        : await ScreenshotOverlayWindow.ExtractBestTextFromImageAsync(image, _settings.Settings, _settings.SharedAccess, ct);
      if (string.IsNullOrWhiteSpace(text))
      {
        if (!ct.IsCancellationRequested && bubble.IsVisible)
        {
          var emptyMessage = LocalizationService.GetString("Screenshot_Status_OcrEmpty", "No text detected.");
          bubble.SetTranslation(anchorRectPx, emptyMessage, string.Empty, emptyMessage, _settings.Settings.DefaultFrom);
        }
        return;
      }

      if (!ct.IsCancellationRequested && bubble.IsVisible)
      {
        bubble.SetLoadingStatus(LocalizationService.GetString("Bubble_Translating", "Translating…"));
      }

      var translated = await _translation.TranslateAsync(text, _settings.Settings.DefaultFrom, _settings.Settings.DefaultTo, ct);
      if (!ct.IsCancellationRequested && bubble.IsVisible)
        bubble.SetTranslation(anchorRectPx, translated, text, sourceLanguage: _settings.Settings.DefaultFrom, targetLanguage: _settings.Settings.DefaultTo);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      // ignore
    }
    catch (Exception ex)
    {
      if (!ct.IsCancellationRequested && bubble.IsVisible)
      {
        var fullMessage = $"(failed) {ex.Message}";
        var displayMessage = fullMessage.Length <= 400 ? fullMessage : fullMessage[..400] + "...";
        bubble.SetTranslation(anchorRectPx, displayMessage, text, fullMessage, _settings.Settings.DefaultFrom);
      }
    }
  }

  private Task ShowSelectedTextTranslationAsync(string text, CancellationToken externalCt)
  {
    return ShowTextTranslationAsync(text, anchorRectPx: null, externalCt);
  }

  private async Task ShowTextTranslationAsync(string text, Rectangle? anchorRectPx, CancellationToken externalCt)
  {
    if (string.IsNullOrWhiteSpace(text))
      return;

    CancelInFlight();
    _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
    var ct = _cts.Token;

    Screen screen;
    Rectangle anchorRect;
    if (anchorRectPx is { Width: > 0, Height: > 0 } explicitAnchor)
    {
      screen = Screen.FromRectangle(explicitAnchor);
      anchorRect = explicitAnchor;
    }
    else
    {
      if (!NativeMethods.GetCursorPos(out var p))
        return;

      screen = Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
      anchorRect = CreateCursorAnchor(screen, p);
    }

    _bubble?.Close();
    _bubble = new BubbleWindow(screen, _settings.Settings.Bubble, RetranslateBubbleTextAsync);
    _bubble.ShowPlaceholder(anchorRect);
    var bubble = _bubble;

    try
    {
      var translated = await _translation.TranslateAsync(text, _settings.Settings.DefaultFrom, _settings.Settings.DefaultTo, ct);
      if (!ct.IsCancellationRequested && bubble.IsVisible)
        bubble.SetTranslation(anchorRect, translated, text, sourceLanguage: _settings.Settings.DefaultFrom, targetLanguage: _settings.Settings.DefaultTo);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      // ignore
    }
    catch (Exception ex)
    {
      if (!ct.IsCancellationRequested && bubble.IsVisible)
      {
        var fullMessage = $"(failed) {ex.Message}";
        var displayMessage = fullMessage.Length <= 400 ? fullMessage : fullMessage[..400] + "...";
        bubble.SetTranslation(anchorRect, displayMessage, text, fullMessage, _settings.Settings.DefaultFrom);
      }
    }
  }

  private Task<string> RetranslateBubbleTextAsync(string text, string targetLanguage, CancellationToken ct)
  {
    return _translation.TranslateAsync(text, "auto", targetLanguage, ct);
  }

  private static Rectangle CreateCursorAnchor(Screen screen, NativeMethods.POINT cursorPos)
  {
    const int AnchorWidth = 18;
    const int AnchorHeight = 18;

    var work = screen.WorkingArea;
    var left = Math.Clamp(cursorPos.X, work.Left, Math.Max(work.Left, work.Right - AnchorWidth));
    var top = Math.Clamp(cursorPos.Y, work.Top, Math.Max(work.Top, work.Bottom - AnchorHeight));
    return new Rectangle(left, top, AnchorWidth, AnchorHeight);
  }

  private void CancelInFlight()
  {
    var cts = Interlocked.Exchange(ref _cts, null);
    if (cts is null)
      return;

    try
    {
      cts.Cancel();
    }
    catch { }
    finally
    {
      cts.Dispose();
    }
  }
}
