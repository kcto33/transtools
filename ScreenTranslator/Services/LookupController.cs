using System.Diagnostics;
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
  private sealed record LookupCapture(
    LookupInput[] Inputs,
    Rectangle Anchor,
    LookupInputKind InputKind,
    long StartedTimestamp);

  private sealed record LookupRequest(
    Func<Action<string>, CancellationToken, Task<LookupAnswer?>> Send,
    Action<LookupAnswer> Accept,
    Func<LookupRequest?>? CreateRetry = null,
    LookupInputKind? MetricKind = null,
    long StartedTimestamp = 0);

  private sealed class SelectionDraft(IReadOnlyList<LookupInput> inputs, Rectangle anchor)
  {
    public List<LookupInput> Inputs { get; } = [.. inputs];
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
    public LookupRequest? FailedRequest { get; set; }
    public SelectionDraft? Draft { get; set; }
    public CancellationTokenSource? VoiceOperation { get; set; }
    public string? LastQuestion { get; set; }
    public string? LastSummary { get; set; }
    public LookupAnswer? LastAnswer { get; set; }
    public string? VoiceSummary { get; set; }
    public string? SummaryBeforeVoice { get; set; }
  }

  private const int MaxHistoryEntries = 15;

  private readonly SettingsService _settings;
  private readonly Func<CancellationToken, Task<string?>> _captureText;
  private readonly Func<CancellationToken, Task<IReadOnlyList<LookupScreenshot>>> _captureRegions;
  private readonly Action<string> _showStatus;
  private readonly LookupQueryService _queries;
  private readonly Func<Task<bool>, Action, Action, CancellationToken, Task<byte[]?>> _recordVoice;
  private readonly Func<LookupBubbleWindow> _createBubble;
  private readonly LookupLatencyTracker? _latencyTracker;
  private readonly List<LookupHistoryEntry> _recentHistory = [];
  private readonly CancellationTokenSource _shutdown = new();
  private Session? _session;
  private bool _selecting;

  internal LookupController(
    SettingsService settings, ClipboardHistoryService clipboard, ScreenshotController screenshots, Action<string> showStatus,
    LookupLatencyTracker? latencyTracker = null)
    : this(settings, new SelectedTextCaptureService(clipboard).TryCaptureAsync, screenshots.SelectLookupRegionsAsync,
      showStatus, new LookupQueryService(exchangeRateCachePath: LookupExchangeRates.GetDefaultCachePath(settings.SettingsPath),
        sharedAccess: settings.SharedAccess),
      LookupMicrophone.RecordAsync, latencyTracker: latencyTracker ?? LookupLatencyTracker.ForSettingsPath(settings.SettingsPath))
  {
  }

  internal LookupController(
    SettingsService settings, Func<CancellationToken, Task<string?>> captureText,
    Func<CancellationToken, Task<IReadOnlyList<LookupScreenshot>>> captureRegions, Action<string> showStatus,
    LookupQueryService queries, Func<Task<bool>, Action, Action, CancellationToken, Task<byte[]?>> recordVoice,
    Func<LookupBubbleWindow>? createBubble = null,
    LookupLatencyTracker? latencyTracker = null)
  {
    _settings = settings;
    _captureText = captureText;
    _captureRegions = captureRegions;
    _showStatus = showStatus;
    _queries = queries;
    _recordVoice = recordVoice;
    _createBubble = createBubble ?? (() => new LookupBubbleWindow(_settings.Settings.Lookup, _settings.Settings.Bubble));
    _latencyTracker = latencyTracker;
  }

  internal IReadOnlyList<LookupHistoryEntry> GetRecentHistory() => _recentHistory.ToArray();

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

    await StartWithCaptureAsync(selection);
  }

  internal async Task StartWithTextAsync(string text, Rectangle? anchor = null)
  {
    if (string.IsNullOrWhiteSpace(text) || _selecting || _shutdown.IsCancellationRequested)
      return;

    _session?.Bubble.Close();
    var startedAt = Stopwatch.GetTimestamp();
    var resolvedAnchor = anchor is { Width: > 0, Height: > 0 } rect ? rect : GetCursorAnchor();
    var selection = new LookupCapture([new LookupInput(text.Trim())], resolvedAnchor, LookupInputKind.SelectedText, startedAt);
    await StartWithCaptureAsync(selection);
  }

  internal async Task StartWithImageAsync(BitmapSource image, Rectangle anchor)
  {
    if (image is null || _selecting || _shutdown.IsCancellationRequested)
      return;

    _session?.Bubble.Close();
    var startedAt = Stopwatch.GetTimestamp();
    var frozen = image.IsFrozen ? image : (BitmapSource)image.GetAsFrozen();
    LookupInput encoded;
    try
    {
      encoded = await Task.Run(() => EncodeImage(frozen, _shutdown.Token), _shutdown.Token);
    }
    catch (OperationCanceledException)
    {
      return;
    }
    catch
    {
      _showStatus(LocalizationService.S("Lookup_CaptureFailed"));
      return;
    }

    if (_shutdown.IsCancellationRequested)
      return;

    var resolvedAnchor = anchor is { Width: > 0, Height: > 0 } ? anchor : GetCursorAnchor();
    var selection = new LookupCapture([encoded], resolvedAnchor, LookupInputKind.SingleScreenshot, startedAt);
    await StartWithCaptureAsync(selection);
  }

  private async Task StartWithCaptureAsync(LookupCapture selection)
  {
    var popup = _createBubble();
    var session = new Session(selection, popup);
    _session = session;
    popup.SetRecentHistory(_recentHistory.ToArray());
    popup.Closed += (_, _) => EndSession(session);
    popup.AddSelectionRequested += async (_, _) => await AddSelectionAsync(session);
    popup.SubmitSelectionsRequested += async (_, _) => await SubmitSupplementAsync(session);
    popup.CancelSelectionsRequested += (_, _) => CancelSupplement(session);
    popup.RemoveSelectionRequested += input => RemoveDraftSelection(session, input);
    popup.RetryRequested += async (_, _) => await RetryQueryAsync(session);
    popup.VoiceHoldStarted += async release => await StartVoiceAsync(session, _ => release, replaceQuestion: false);
    popup.VoiceRetryHoldStarted += async release => await StartVoiceAsync(session, _ => release, replaceQuestion: true);
    popup.CurrencySwitchRequested += async target => await SwitchCurrencyAsync(session, target);
    popup.TextFollowUpRequested += async question => await SubmitTextFollowUpAsync(session, question);
    popup.HistoryEntrySelected += entry => RestoreHistoryEntry(session, entry);
    var query = SubmitAsync(session, null, selection.InputKind, selection.StartedTimestamp);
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

    if (session.VoiceOperation is not null || session.Draft is not null || (replaceQuestion && session.LastQuestion is null))
      return;

    var ct = session.Lifetime.Token;
    using var releaseLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
    session.VoiceOperation = releaseLifetime;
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
      await SubmitVoiceAsync(session, audio, replaceQuestion, releaseLifetime);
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
      EndVoiceOperation(session, releaseLifetime);
    }
  }

  private Task SubmitVoiceAsync(Session session, byte[] audio, bool replaceQuestion, CancellationTokenSource operation)
  {
    var settings = _settings.Settings.Lookup;
    var input = session.Inputs.ToArray();
    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    var preferred = PreferredCurrency(settings);
    var beforeVoice = replaceQuestion ? session.SummaryBeforeVoice : session.LastSummary;
    var history = session.Turns.ToList();
    if (!replaceQuestion && session.LastQuestion is { } previousQuestion && session.VoiceSummary is { } previousAnswer)
    {
      history.Add(new LookupTurn(previousQuestion, previousAnswer));
      if (history.Count > 4)
        history.RemoveAt(0);
    }
    var turns = GetVoiceContext(history, beforeVoice);
    string? question = null;
    var forceSearch = false;

    var request = new LookupRequest(async (showSummary, ct) =>
    {
      var transcriptCommit = Task.CompletedTask;
      LookupVoiceAnswer reply;
      try
      {
        reply = await _queries.QueryVoiceAsync(settings, input, turns, audio, preferred, chinese,
          transcript => transcriptCommit = session.Bubble.Dispatcher.InvokeAsync(() => CommitTranscript(transcript, ct)).Task,
          showSummary, () => forceSearch = true, ct).ConfigureAwait(false);
      }
      finally
      {
        // A failed answer can arrive after the recognized question but before the UI has applied it.
        await transcriptCommit.ConfigureAwait(false);
      }

      if (reply.Transcript is null)
      {
        await session.Bubble.Dispatcher.InvokeAsync(() =>
        {
          if (!ct.IsCancellationRequested && ReferenceEquals(_session, session))
            _showStatus(LocalizationService.S("Lookup_NoSpeech"));
        });
      }
      return reply.Answer;
    }, result => AcceptVoiceAnswer(session, settings, question, result, learnPreference: true),
      () => question is { } transcript
        ? CreateTextRequest(session, settings, input, turns, transcript, LookupCurrency.GetExplicitTarget(transcript) ?? preferred,
          chinese, learnPreference: true, forceSearch: forceSearch)
        : null);
    return RunQueryAsync(session, request);

    void CommitTranscript(string transcript, CancellationToken ct)
    {
      if (question is not null || ct.IsCancellationRequested || !ReferenceEquals(_session, session))
        return;

      question = transcript;
      session.Turns.Clear();
      session.Turns.AddRange(history);
      session.SummaryBeforeVoice = beforeVoice;
      session.LastSummary = beforeVoice;
      session.LastQuestion = transcript;
      session.VoiceSummary = null;
      session.Bubble.SetVoiceTranscript(transcript);
      EndVoiceOperation(session, operation);
    }
  }

  private void EndVoiceOperation(Session session, CancellationTokenSource operation)
  {
    if (!ReferenceEquals(session.VoiceOperation, operation))
      return;

    session.VoiceOperation = null;
    if (ReferenceEquals(_session, session))
      session.Bubble.SetVoiceActivity(null);
  }

  private async Task AddSelectionAsync(Session session)
  {
    if (_selecting || session.VoiceOperation is not null || !ReferenceEquals(session, _session))
      return;

    if (session.Draft is null)
    {
      session.Draft = new SelectionDraft(session.Inputs, session.Anchor);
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
    if (_selecting || !ReferenceEquals(session, _session) || session.Draft is not { } draft || !CanSubmitDraft(session, draft))
      return;

    session.Inputs.Clear();
    session.Inputs.AddRange(draft.Inputs);
    session.Anchor = draft.Anchor;
    session.Draft = null;
    session.Bubble.SetSupplementMode(null);
    var submittedAt = Stopwatch.GetTimestamp();
    var kind = session.Inputs.Count > 1
      ? LookupInputKind.MultiRegion
      : session.Inputs.Any(i => i.Image is not null) ? LookupInputKind.SingleScreenshot : LookupInputKind.SelectedText;
    var query = SubmitAsync(session, session.LastQuestion, kind, submittedAt);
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

  private void RemoveDraftSelection(Session session, LookupInput input)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.Draft is not { } draft)
      return;

    var index = draft.Inputs.FindIndex(candidate => ReferenceEquals(candidate, input));
    if (index < 0)
      return;

    draft.Inputs.RemoveAt(index);
    ShowDraft(session, draft);
  }

  private void ShowDraft(Session session, SelectionDraft draft)
  {
    var hotkey = LookupSettings.GetHotkey(_settings.Settings.Lookup.Hotkey, LookupSettings.DefaultHotkey);
    session.Bubble.SetSupplementMode(draft.Inputs.ToArray(), CanSubmitDraft(session, draft), hotkey);
  }

  private static bool CanSubmitDraft(Session session, SelectionDraft draft) =>
    draft.Inputs.Count > 0 && !draft.Inputs.SequenceEqual(session.Inputs, ReferenceEqualityComparer.Instance);

  private async Task<LookupCapture?> SelectAsync(bool preferText, Session? existing)
  {
    _selecting = true;
    var ct = existing?.Lifetime.Token ?? _shutdown.Token;
    try
    {
      existing?.Bubble.SetSelecting(true);
      if (preferText)
      {
        var textHotkeyPressedAt = Stopwatch.GetTimestamp();
        var text = await _captureText(ct);
        var selected = existing?.Draft?.Inputs ?? existing?.Inputs;
        if (!string.IsNullOrWhiteSpace(text) && selected?.Any(input => input.Text == text) != true)
          return new LookupCapture([new LookupInput(text)], GetCursorAnchor(), LookupInputKind.SelectedText, textHotkeyPressedAt);
      }

      existing?.Bubble.Hide();
      var regions = await _captureRegions(ct);
      if (regions.Count == 0)
        return null;

      // Timing for screenshot/multi-region starts right when the user finishes selecting and submits.
      var selectionSubmittedAt = Stopwatch.GetTimestamp();
      var inputs = await Task.Run(() => regions.Select(region => EncodeImage(region.Image, ct)).ToArray(), ct);
      var kind = regions.Count > 1 ? LookupInputKind.MultiRegion : LookupInputKind.SingleScreenshot;
      return new LookupCapture(inputs, regions[^1].Bounds, kind, selectionSubmittedAt);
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

  private Task SubmitAsync(Session session, string? question, LookupInputKind? metricKind = null, long startedTimestamp = 0)
  {
    var settings = _settings.Settings.Lookup;
    var target = (question is null ? null : LookupCurrency.GetExplicitTarget(question)) ?? PreferredCurrency(settings);
    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    var inputs = session.Inputs.ToArray();
    var turns = GetVoiceContext(session.Turns, question is null ? null : session.SummaryBeforeVoice);
    return RunQueryAsync(session, CreateTextRequest(session, settings, inputs, turns, question, target, chinese,
      metricKind: metricKind, startedTimestamp: startedTimestamp));
  }

  private LookupRequest CreateTextRequest(Session session, LookupSettings settings, LookupInput[] inputs, LookupTurn[] turns,
    string? question, string target, bool chinese, bool learnPreference = false, bool forceSearch = false,
    LookupInputKind? metricKind = null, long startedTimestamp = 0) =>
    new(async (showSummary, ct) =>
        await _queries.QueryAsync(settings, inputs, turns, question, target, chinese, showSummary, forceSearch, ct).ConfigureAwait(false),
      result => AcceptVoiceAnswer(session, settings, question, result, learnPreference),
      MetricKind: metricKind,
      StartedTimestamp: startedTimestamp);

  private void AcceptVoiceAnswer(Session session, LookupSettings settings, string? question, LookupAnswer result, bool learnPreference)
  {
    if (question is null)
      return;

    session.VoiceSummary = result.Summary;
    if (learnPreference && result.CurrencyConverted && LookupCurrency.GetExplicitTarget(question) is { } target &&
        LookupCurrency.ObservePreference(settings, target))
      _settings.Save();
  }

  private Task SubmitTextFollowUpAsync(Session session, string rawQuestion)
  {
    var question = rawQuestion?.Trim();
    if (string.IsNullOrWhiteSpace(question) ||
        _selecting ||
        !ReferenceEquals(session, _session) ||
        session.VoiceOperation is not null ||
        session.Draft is not null)
    {
      return Task.CompletedTask;
    }

    var settings = _settings.Settings.Lookup;
    var inputs = session.Inputs.ToArray();
    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    var preferred = PreferredCurrency(settings);
    var beforeFollowUp = session.LastSummary;
    var history = session.Turns.ToList();
    if (session.LastQuestion is { } previousQuestion && session.VoiceSummary is { } previousAnswer)
    {
      history.Add(new LookupTurn(previousQuestion, previousAnswer));
      if (history.Count > 4)
        history.RemoveAt(0);
    }

    var turns = GetVoiceContext(history, beforeFollowUp);
    session.Turns.Clear();
    session.Turns.AddRange(history);
    session.SummaryBeforeVoice = beforeFollowUp;
    session.LastQuestion = question;
    session.VoiceSummary = null;
    session.Bubble.SetVoiceTranscript(question);

    var target = LookupCurrency.GetExplicitTarget(question) ?? preferred;
    return RunQueryAsync(session, CreateTextRequest(session, settings, inputs, turns, question, target, chinese, learnPreference: true));
  }

  private void RestoreHistoryEntry(Session session, LookupHistoryEntry entry)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.VoiceOperation is not null)
      return;

    session.Request?.Cancel();
    session.Request = null;
    session.FailedRequest = null;
    session.Draft = null;
    session.Turns.Clear();
    session.Inputs.Clear();
    session.Inputs.AddRange(entry.Inputs);
    session.LastQuestion = entry.Question;
    session.LastSummary = entry.Answer.Summary;
    session.LastAnswer = entry.Answer;
    session.VoiceSummary = entry.Question is not null ? entry.Answer.Summary : null;
    session.SummaryBeforeVoice = null;

    session.Bubble.SetSupplementMode(null);
    session.Bubble.SetRetryAvailable(false);
    session.Bubble.SetQueryRunning(false);
    session.Bubble.SetVoiceTranscript(entry.Question ?? string.Empty);
    session.Bubble.SetAnswer(entry.Answer);
    session.Bubble.CloseHistoryPanel();
  }

  private void RecordHistory(Session session, LookupAnswer answer)
  {
    if (string.IsNullOrWhiteSpace(answer.Summary) || answer.Summary == "…")
      return;

    var label = BuildInputLabel(session.Inputs);
    var entry = new LookupHistoryEntry(
      DateTimeOffset.Now,
      label,
      session.LastQuestion,
      answer,
      session.Inputs.ToArray());

    _recentHistory.RemoveAll(existing =>
      string.Equals(existing.Answer.Summary, entry.Answer.Summary, StringComparison.Ordinal) &&
      string.Equals(existing.Question, entry.Question, StringComparison.Ordinal));
    _recentHistory.Insert(0, entry);
    if (_recentHistory.Count > MaxHistoryEntries)
      _recentHistory.RemoveRange(MaxHistoryEntries, _recentHistory.Count - MaxHistoryEntries);

    session.Bubble.SetRecentHistory(_recentHistory.ToArray());
  }

  private static string BuildInputLabel(IReadOnlyList<LookupInput> inputs)
  {
    var firstText = inputs.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Text))?.Text?.Trim();
    if (!string.IsNullOrWhiteSpace(firstText))
    {
      var singleLine = firstText.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
      return singleLine.Length <= 32 ? singleLine : singleLine[..29] + "...";
    }

    var imageCount = inputs.Count(i => i.Image is { Length: > 0 });
    return imageCount > 1
      ? string.Format(LocalizationService.S("Lookup_HistoryImagesLabel", "{0} screenshots"), imageCount)
      : LocalizationService.S("Lookup_SelectedScreenshot", "Screenshot");
  }

  private Task RetryQueryAsync(Session session)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.VoiceOperation is not null || session.Draft is not null ||
        session.Request is not null || session.FailedRequest is not { } request)
      return Task.CompletedTask;

    session.Bubble.SetAnswer(new LookupAnswer("…"));
    return RunQueryAsync(session, request);
  }

  private static LookupTurn[] GetVoiceContext(IReadOnlyList<LookupTurn> history, string? previousSummary) =>
    history.Count == 0 && previousSummary is not null ? [new LookupTurn(string.Empty, previousSummary)] : history.ToArray();

  private static string PreferredCurrency(LookupSettings settings) =>
    LookupCurrency.IsCode(settings.PreferredCurrency) ? settings.PreferredCurrency : LookupSettings.DefaultCurrency;

  private async Task RunQueryAsync(Session session, LookupRequest lookup)
  {
    if (!ReferenceEquals(session, _session))
      return;

    session.Request?.Cancel();
    using var request = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
    session.Request = request;
    session.FailedRequest = null;
    var ct = request.Token;
    var metricStart = lookup.StartedTimestamp > 0 ? lookup.StartedTimestamp : Stopwatch.GetTimestamp();
    long firstConclusionMs = -1;
    session.Bubble.SetRetryAvailable(false);
    session.Bubble.SetQueryRunning(true);

    try
    {
      var result = await Task.Run(() => lookup.Send(ShowSummary, ct), ct);
      if (result is null || ct.IsCancellationRequested || !ReferenceEquals(session, _session))
        return;

      if (lookup.MetricKind is { } metricKind && _latencyTracker is not null &&
          LookupLatencyTracker.IsMeaningfulConclusion(result.Summary, isFinal: true))
      {
        var totalMs = (long)Stopwatch.GetElapsedTime(metricStart).TotalMilliseconds;
        var recordedFirst = Interlocked.Read(ref firstConclusionMs);
        _latencyTracker.Record(metricKind, recordedFirst >= 0 ? recordedFirst : totalMs, totalMs);
      }

      session.Bubble.SetAnswer(result);
      session.LastSummary = result.Summary;
      session.LastAnswer = result;
      lookup.Accept(result);
      RecordHistory(session, result);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
      if (!ct.IsCancellationRequested && ReferenceEquals(session, _session) && ReferenceEquals(session.Request, request))
      {
        session.FailedRequest = lookup.CreateRetry?.Invoke() ?? lookup;
        session.Bubble.SetAnswer(new LookupAnswer(LocalizationService.S(ErrorKey(ex))));
        session.Bubble.SetRetryAvailable(true);
      }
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
      if (lookup.MetricKind is not null &&
          Interlocked.Read(ref firstConclusionMs) < 0 &&
          LookupLatencyTracker.IsMeaningfulConclusion(summary, isFinal: false))
      {
        var elapsed = (long)Stopwatch.GetElapsedTime(metricStart).TotalMilliseconds;
        Interlocked.CompareExchange(ref firstConclusionMs, elapsed, -1);
      }

      _ = session.Bubble.Dispatcher.InvokeAsync(() =>
      {
        if (!ct.IsCancellationRequested && ReferenceEquals(session.Request, request) && ReferenceEquals(session, _session))
          session.Bubble.SetAnswer(new LookupAnswer(summary));
      });
    }
  }

  private async Task SwitchCurrencyAsync(Session session, string targetCurrency)
  {
    if (_selecting || !ReferenceEquals(session, _session) || session.Request is not null ||
        session.LastAnswer is not { Currency: not null } currentAnswer)
      return;

    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    using var request = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
    session.Request = request;
    session.Bubble.SetQueryRunning(true);
    try
    {
      var updated = await Task.Run(
        () => _queries.ConvertAnswerCurrencyAsync(currentAnswer, targetCurrency, chinese, request.Token),
        request.Token);
      if (request.IsCancellationRequested || !ReferenceEquals(session, _session))
        return;

      session.LastAnswer = updated;
      session.LastSummary = updated.Summary;
      session.Bubble.SetAnswer(updated);
      if (updated.CurrencyConverted &&
          LookupCurrency.ObservePreference(_settings.Settings.Lookup, targetCurrency))
      {
        _settings.Save();
      }
    }
    catch (OperationCanceledException) when (request.IsCancellationRequested)
    {
    }
    catch
    {
      // Keep previous converted answer intact if rate lookup fails transiently.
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
  }

  private void EndSession(Session session)
  {
    if (ReferenceEquals(session, _session))
      _session = null;
    session.Lifetime.Cancel();
    session.Lifetime.Dispose();
    session.Inputs.Clear();
    session.FailedRequest = null;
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
    SharedAccessException error => error.MessageKey,
    OperationCanceledException => "Lookup_TimedOut",
    _ => "Lookup_RequestFailed",
  };
}
