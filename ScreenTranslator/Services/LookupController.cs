using System.Drawing;
using System.IO;
using System.Windows.Media.Imaging;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Windows;
using WpfScaleTransform = System.Windows.Media.ScaleTransform;

namespace ScreenTranslator.Services;

internal sealed class LookupController : IDisposable
{
  private sealed record LookupCapture(LookupInput[] Inputs, Rectangle Anchor);

  private sealed class SelectionDraft(Rectangle anchor)
  {
    public List<LookupInput> Inputs { get; } = [];
    public Rectangle Anchor { get; set; } = anchor;
  }

  private sealed class Session(LookupCapture capture, LookupBubbleWindow bubble)
  {
    public List<LookupInput> Inputs { get; } = [.. capture.Inputs];
    public List<LookupTurn> Turns { get; } = [];
    public LookupBubbleWindow Bubble { get; } = bubble;
    public Rectangle Anchor { get; set; } = capture.Anchor;
    public CancellationTokenSource Lifetime { get; } = new();
    public CancellationTokenSource? Request { get; set; }
    public SelectionDraft? Draft { get; set; }
    public bool VoiceActive { get; set; }
    public string? LastQuestion { get; set; }
    public string? LastSummary { get; set; }
    public string? VoiceSummary { get; set; }
    public string? SummaryBeforeVoice { get; set; }
  }

  private readonly SettingsService _settings;
  private readonly Func<CancellationToken, Task<string?>> _captureText;
  private readonly Func<CancellationToken, Task<IReadOnlyList<LookupScreenshot>>> _captureRegions;
  private readonly Action<string> _showStatus;
  private readonly LookupQueryService _queries;
  private readonly Func<Task<bool>, Action, Action, CancellationToken, Task<byte[]?>> _recordVoice;
  private readonly Func<LookupBubbleWindow> _createBubble;
  private readonly CancellationTokenSource _shutdown = new();
  private Session? _session;
  private bool _selecting;

  internal LookupController(
    SettingsService settings, ClipboardHistoryService clipboard, ScreenshotController screenshots, Action<string> showStatus)
    : this(settings, new SelectedTextCaptureService(clipboard).TryCaptureAsync, screenshots.SelectLookupRegionsAsync,
      showStatus, new LookupQueryService(), LookupMicrophone.RecordAsync)
  {
  }

  internal LookupController(
    SettingsService settings, Func<CancellationToken, Task<string?>> captureText,
    Func<CancellationToken, Task<IReadOnlyList<LookupScreenshot>>> captureRegions, Action<string> showStatus,
    LookupQueryService queries, Func<Task<bool>, Action, Action, CancellationToken, Task<byte[]?>> recordVoice,
    Func<LookupBubbleWindow>? createBubble = null)
  {
    _settings = settings;
    _captureText = captureText;
    _captureRegions = captureRegions;
    _showStatus = showStatus;
    _queries = queries;
    _recordVoice = recordVoice;
    _createBubble = createBubble ?? (() => new LookupBubbleWindow(_settings.Settings.Lookup, _settings.Settings.Bubble));
  }

  internal async Task StartAsync(bool preferText = true)
  {
    if (_selecting || _shutdown.IsCancellationRequested)
      return;

    if (_session is { Draft: not null } collecting)
    {
      await CaptureSupplementAsync(collecting, preferText);
      return;
    }

    _session?.Bubble.Close();
    var selection = await SelectAsync(preferText, null);
    if (selection is null || _shutdown.IsCancellationRequested)
      return;

    var popup = _createBubble();
    var session = new Session(selection, popup);
    _session = session;
    popup.Closed += (_, _) => EndSession(session);
    popup.AddSelectionRequested += async (_, _) => await AddSelectionAsync(session);
    popup.SubmitSelectionsRequested += async (_, _) => await SubmitSupplementAsync(session);
    popup.CancelSelectionsRequested += (_, _) => CancelSupplement(session);
    popup.VoiceHoldStarted += async release => await StartVoiceAsync(session, _ => release, replaceQuestion: false);
    popup.VoiceRetryHoldStarted += async release => await StartVoiceAsync(session, _ => release, replaceQuestion: true);
    var query = SubmitAsync(session, null);
    popup.ShowAt(selection.Anchor);
    await query;
  }

  internal Task StartVoiceAsync(Func<bool> isKeyHeld) =>
    StartVoiceAsync(_session, ct => HotkeyService.WaitForReleaseAsync(isKeyHeld, ct), replaceQuestion: false);

  private async Task StartVoiceAsync(Session? session, Func<CancellationToken, Task<bool>> waitForRelease, bool replaceQuestion)
  {
    if (session is null || _selecting || !ReferenceEquals(session, _session))
    {
      if (session is null && !_selecting)
        _showStatus(LocalizationService.S("Lookup_VoiceNeedsSelection"));
      return;
    }

    if (session.VoiceActive || session.Draft is not null || (replaceQuestion && session.LastQuestion is null))
      return;

    session.VoiceActive = true;
    var ct = session.Lifetime.Token;
    using var releaseLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
    string? question = null;
    try
    {
      var release = waitForRelease(releaseLifetime.Token);
      if (release.IsCompleted)
        return;

      _queries.ValidateVoiceConfiguration(_settings.Settings.Lookup);
      session.Bubble.SetVoiceActivity("Lookup_VoiceStarting", recording: true);
      byte[]? audio;
      try
      {
        audio = await _recordVoice(release,
          () => session.Bubble.SetVoiceActivity("Lookup_VoiceRecording", recording: true),
          () => session.Bubble.SetVoiceActivity("Lookup_VoiceLimitReached", recording: true), ct);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        throw new LookupException("Lookup_MicrophoneFailed");
      }

      if (audio is null || ct.IsCancellationRequested)
        return;

      session.Bubble.SetVoiceActivity("Lookup_VoiceTranscribing");
      question = await _queries.TranscribeAsync(_settings.Settings.Lookup, audio, ct);
      ct.ThrowIfCancellationRequested();
      if (string.IsNullOrWhiteSpace(question))
      {
        _showStatus(LocalizationService.S("Lookup_NoSpeech"));
        return;
      }
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
      if (ReferenceEquals(_session, session))
        _showStatus(LocalizationService.S(ErrorKey(ex)));
    }
    finally
    {
      releaseLifetime.Cancel();
      session.VoiceActive = false;
      if (ReferenceEquals(_session, session))
        session.Bubble.SetVoiceActivity(null);
    }

    if (question is not null && !ct.IsCancellationRequested && ReferenceEquals(_session, session))
    {
      if (!replaceQuestion)
      {
        if (session.LastQuestion is { } previousQuestion && session.VoiceSummary is { } previousAnswer)
        {
          session.Turns.Add(new LookupTurn(previousQuestion, previousAnswer));
          if (session.Turns.Count > 4)
            session.Turns.RemoveAt(0);
        }
        session.SummaryBeforeVoice = session.LastSummary;
      }
      else
      {
        session.LastSummary = session.SummaryBeforeVoice;
      }

      session.LastQuestion = question;
      session.VoiceSummary = null;
      session.Bubble.SetVoiceTranscript(question);
      await SubmitAsync(session, question, learnPreference: true);
    }
  }

  private async Task AddSelectionAsync(Session session)
  {
    if (_selecting || session.VoiceActive || !ReferenceEquals(session, _session))
      return;

    if (session.Draft is null)
    {
      session.Draft = new SelectionDraft(session.Anchor);
      ShowDraft(session, session.Draft);
      return;
    }

    await CaptureSupplementAsync(session, preferText: true);
  }

  private async Task CaptureSupplementAsync(Session session, bool preferText)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.Draft is not { } draft)
      return;

    var selection = await SelectAsync(preferText, session);
    if (!ReferenceEquals(_session, session) || !ReferenceEquals(session.Draft, draft))
      return;

    if (selection is not null)
    {
      draft.Inputs.AddRange(selection.Inputs);
      draft.Anchor = selection.Anchor;
      ShowDraft(session, draft);
    }
    if (selection is not null || !session.Bubble.IsVisible)
      session.Bubble.ShowAt(draft.Anchor);
  }

  private async Task SubmitSupplementAsync(Session session)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.Draft is not { Inputs.Count: > 0 } draft)
      return;

    session.Inputs.AddRange(draft.Inputs);
    session.Anchor = draft.Anchor;
    session.Draft = null;
    session.Bubble.SetSupplementMode(null);
    var query = SubmitAsync(session, session.LastQuestion);
    session.Bubble.ShowAt(session.Anchor);
    await query;
  }

  private void CancelSupplement(Session session)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.Draft is null)
      return;

    session.Draft = null;
    session.Bubble.SetSupplementMode(null);
    session.Bubble.ShowAt(session.Anchor);
  }

  private void ShowDraft(Session session, SelectionDraft draft)
  {
    var hotkey = LookupSettings.GetHotkey(_settings.Settings.Lookup.Hotkey, LookupSettings.DefaultHotkey);
    session.Bubble.SetSupplementMode(session.Inputs.Count + draft.Inputs.Count, draft.Inputs.Count > 0, hotkey);
  }

  private async Task<LookupCapture?> SelectAsync(bool preferText, Session? existing)
  {
    _selecting = true;
    var ct = existing?.Lifetime.Token ?? _shutdown.Token;
    try
    {
      existing?.Bubble.SetSelecting(true);
      if (preferText)
      {
        // A still-held Alt, Shift, or Win would turn the simulated Ctrl+C into another shortcut.
        var deadline = Environment.TickCount64 + 220;
        while (HotkeyService.HasCopyInterferingModifiers() && Environment.TickCount64 < deadline)
          await Task.Delay(12, ct);

        if (!HotkeyService.HasCopyInterferingModifiers())
        {
          var text = await _captureText(ct);
          if (!string.IsNullOrWhiteSpace(text) && existing?.Inputs.Any(input => input.Text == text) != true &&
              existing?.Draft?.Inputs.Any(input => input.Text == text) != true)
            return new LookupCapture([new LookupInput(text)], GetCursorAnchor());
        }
      }

      existing?.Bubble.Hide();
      var regions = await _captureRegions(ct);
      if (regions.Count == 0)
        return null;

      var inputs = await Task.Run(() => regions.Select(region => EncodeImage(region.Image, ct)).ToArray(), ct);
      return new LookupCapture(inputs, regions[^1].Bounds);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      return null;
    }
    catch (Exception ex)
    {
      _showStatus(LocalizationService.S(ex is LookupException lookupError ? lookupError.MessageKey : "Lookup_CaptureFailed"));
      return null;
    }
    finally
    {
      _selecting = false;
      if (existing is not null && ReferenceEquals(existing, _session))
        existing.Bubble.SetSelecting(false);
    }
  }

  private async Task SubmitAsync(Session session, string? question, bool learnPreference = false)
  {
    if (!ReferenceEquals(session, _session))
      return;

    session.Request?.Cancel();
    using var request = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
    session.Request = request;
    var ct = request.Token;
    session.Bubble.SetQueryRunning(true);

    var settings = _settings.Settings.Lookup;
    var explicitTarget = question is null ? null : LookupCurrency.GetExplicitTarget(question);
    var preferred = LookupCurrency.IsCode(settings.PreferredCurrency) ? settings.PreferredCurrency : LookupSettings.DefaultCurrency;
    var target = explicitTarget ?? preferred;
    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    var inputs = session.Inputs.ToArray();
    var turns = session.Turns.ToArray();
    if (turns.Length == 0 && question is not null && session.SummaryBeforeVoice is { } summary)
      turns = [new LookupTurn(string.Empty, summary)];

    try
    {
      var result = await Task.Run(() =>
        _queries.QueryAsync(settings, inputs, turns, question, target, chinese, ShowSummary, ct), ct);
      if (ct.IsCancellationRequested || !ReferenceEquals(session, _session))
        return;

      session.Bubble.SetAnswer(result);
      session.LastSummary = result.Summary;
      if (question is not null)
        session.VoiceSummary = result.Summary;
      if (learnPreference && explicitTarget is not null && result.CurrencyConverted && LookupCurrency.ObservePreference(settings, explicitTarget))
        _settings.Save();
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
      if (!ct.IsCancellationRequested && ReferenceEquals(session, _session))
        session.Bubble.SetAnswer(new LookupAnswer(LocalizationService.S(ErrorKey(ex))));
    }
    finally
    {
      if (ReferenceEquals(session.Request, request))
      {
        session.Request = null;
        if (ReferenceEquals(session, _session))
          session.Bubble.SetQueryRunning(false);
      }
    }

    void ShowSummary(string summary)
    {
      _ = session.Bubble.Dispatcher.InvokeAsync(() =>
      {
        if (!ct.IsCancellationRequested && ReferenceEquals(session.Request, request) && ReferenceEquals(session, _session))
          session.Bubble.SetAnswer(new LookupAnswer(summary));
      });
    }
  }

  private void EndSession(Session session)
  {
    if (ReferenceEquals(session, _session))
      _session = null;
    session.Lifetime.Cancel();
    session.Lifetime.Dispose();
    session.Inputs.Clear();
    session.Draft = null;
    session.Turns.Clear();
  }

  public void Dispose()
  {
    _shutdown.Cancel();
    _session?.Bubble.Close();
    _shutdown.Dispose();
  }

  private static Rectangle GetCursorAnchor()
  {
    return NativeMethods.GetCursorPos(out var p) ? new Rectangle(p.X, p.Y, 16, 16) : new Rectangle(0, 0, 16, 16);
  }

  internal static LookupInput EncodeImage(BitmapSource image, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    const int MaxEdge = 1280;
    var longestEdge = Math.Max(image.PixelWidth, image.PixelHeight);
    if (longestEdge > MaxEdge)
    {
      var scale = (double)MaxEdge / longestEdge;
      image = new TransformedBitmap(image, new WpfScaleTransform(scale, scale));
    }

    var useJpeg = (long)image.PixelWidth * image.PixelHeight >= 300_000;
    BitmapEncoder encoder = useJpeg ? new JpegBitmapEncoder { QualityLevel = 85 } : new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(image));
    using var stream = new MemoryStream();
    encoder.Save(stream);
    return new LookupInput(null, stream.ToArray(), useJpeg ? "image/jpeg" : "image/png");
  }

  private static string ErrorKey(Exception exception) => exception switch
  {
    LookupException error => error.MessageKey,
    OperationCanceledException => "Lookup_TimedOut",
    _ => "Lookup_RequestFailed",
  };
}
