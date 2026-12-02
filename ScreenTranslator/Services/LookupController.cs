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

  private sealed class Session(LookupCapture capture, LookupBubbleWindow bubble)
  {
    public List<LookupInput> Inputs { get; } = [.. capture.Inputs];
    public List<LookupTurn> Turns { get; } = [];
    public LookupBubbleWindow Bubble { get; } = bubble;
    public Rectangle Anchor { get; set; } = capture.Anchor;
    public CancellationTokenSource Lifetime { get; } = new();
    public CancellationTokenSource? Request { get; set; }
    public bool VoiceActive { get; set; }
    public string? LastQuestion { get; set; }
    public string? LastSummary { get; set; }
  }

  private readonly SettingsService _settings;
  private readonly SelectedTextCaptureService _selectedText;
  private readonly ScreenshotController _screenshots;
  private readonly Action<string> _showStatus;
  private readonly LookupQueryService _queries = new();
  private readonly CancellationTokenSource _shutdown = new();
  private Session? _session;
  private bool _selecting;

  internal LookupController(
    SettingsService settings, ClipboardHistoryService clipboard, ScreenshotController screenshots, Action<string> showStatus)
  {
    _settings = settings;
    _selectedText = new SelectedTextCaptureService(clipboard);
    _screenshots = screenshots;
    _showStatus = showStatus;
  }

  internal async Task StartAsync(bool preferText = true)
  {
    if (_selecting || _shutdown.IsCancellationRequested)
      return;

    _session?.Bubble.Close();
    var selection = await SelectAsync(preferText, null);
    if (selection is null || _shutdown.IsCancellationRequested)
      return;

    var popup = new LookupBubbleWindow(_settings.Settings.Lookup, _settings.Settings.Bubble);
    var session = new Session(selection, popup);
    _session = session;
    popup.Closed += (_, _) => EndSession(session);
    popup.AddSelectionRequested += async (_, _) => await AddSelectionAsync(session);
    popup.VoiceHoldStarted += async release => await StartVoiceAsync(session, _ => release);
    var query = SubmitAsync(session, null);
    popup.ShowAt(selection.Anchor);
    await query;
  }

  internal Task StartVoiceAsync(Func<bool> isKeyHeld) =>
    StartVoiceAsync(_session, ct => HotkeyService.WaitForReleaseAsync(isKeyHeld, ct));

  private async Task StartVoiceAsync(Session? session, Func<CancellationToken, Task<bool>> waitForRelease)
  {
    if (session is null || _selecting || !ReferenceEquals(session, _session))
    {
      if (session is null && !_selecting)
        _showStatus(LocalizationService.S("Lookup_VoiceNeedsSelection"));
      return;
    }

    if (session.VoiceActive)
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
        audio = await LookupMicrophone.RecordAsync(release,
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
      session.LastQuestion = question;
      await SubmitAsync(session, question, learnPreference: true);
    }
  }

  private async Task AddSelectionAsync(Session session)
  {
    if (_selecting || session.VoiceActive || !ReferenceEquals(session, _session))
      return;

    var selection = await SelectAsync(true, session);
    if (selection is null || !ReferenceEquals(_session, session))
      return;

    session.Inputs.AddRange(selection.Inputs);
    session.Anchor = selection.Anchor;
    var query = SubmitAsync(session, session.LastQuestion);
    session.Bubble.ShowAt(session.Anchor);
    await query;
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
          var text = await _selectedText.TryCaptureAsync(ct);
          if (!string.IsNullOrWhiteSpace(text) && existing?.Inputs.Any(input => input.Text == text) != true)
            return new LookupCapture([new LookupInput(text)], GetCursorAnchor());
        }
      }

      existing?.Bubble.Hide();
      var regions = await _screenshots.SelectLookupRegionsAsync(ct);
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
      {
        existing.Bubble.SetSelecting(false);
        if (!existing.Bubble.IsVisible)
          existing.Bubble.ShowAt(existing.Anchor);
      }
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
    if (turns.Length == 0 && question is not null && session.LastSummary is { } summary)
      turns = [new LookupTurn(string.Empty, summary)];

    try
    {
      var result = await Task.Run(() =>
        _queries.QueryAsync(settings, inputs, turns, question, target, chinese, ShowSummary, ct), ct);
      if (ct.IsCancellationRequested || !ReferenceEquals(session, _session))
        return;

      session.Bubble.SetAnswer(result);
      session.LastSummary = result.Summary;
      if (learnPreference && question is not null)
      {
        session.Turns.Add(new LookupTurn(question, result.Summary));
        if (session.Turns.Count > 4)
          session.Turns.RemoveAt(0);
        if (explicitTarget is not null && result.CurrencyConverted && LookupCurrency.ObservePreference(settings, explicitTarget))
          _settings.Save();
      }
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
