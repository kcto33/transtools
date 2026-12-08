using System.Globalization;
using System.Net.Http;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

internal sealed class LookupQueryService
{
  private static readonly TimeSpan LocalEvidenceGrace = TimeSpan.FromMilliseconds(100);
  private static readonly TimeSpan LocalQuoteGrace = TimeSpan.FromMilliseconds(650);
  private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
  {
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
    AllowAutoRedirect = false,
    AutomaticDecompression = System.Net.DecompressionMethods.All,
  });

  private readonly QwenLookupClient _qwen;
  private readonly SharedAccessService? _sharedAccess;
  private readonly LookupExchangeRates _rates;
  private readonly Func<byte[], CancellationToken, Task<LookupMenuPrice?>> _readMenuPrice;

  internal LookupQueryService(
    HttpClient? client = null,
    Func<byte[], CancellationToken, Task<LookupMenuPrice?>>? readMenuPrice = null,
    string? exchangeRateCachePath = null,
    SharedAccessService? sharedAccess = null)
  {
    _sharedAccess = sharedAccess;
    _qwen = new QwenLookupClient(client ?? SharedClient, sharedAccess);
    _rates = new LookupExchangeRates(client ?? SharedClient, exchangeRateCachePath);
    _readMenuPrice = readMenuPrice ?? LookupMenuPrice.ReadAsync;
  }

  internal void ValidateVoiceConfiguration(LookupSettings settings) => _qwen.ValidateConfiguration(settings);

  internal Task<string> TranscribeAsync(LookupSettings settings, byte[] audio, CancellationToken ct) =>
    _qwen.TranscribeAsync(settings, audio, ct);

  internal Task<LookupVoiceAnswer> QueryVoiceAsync(
    LookupSettings settings, IReadOnlyList<LookupInput> inputs, IReadOnlyList<LookupTurn> previousTurns,
    byte[] audio, string preferredCurrency, bool chinese, Action<string> showTranscript, Action<string> showSummary,
    CancellationToken ct) =>
    QueryVoiceAsync(settings, inputs, previousTurns, audio, preferredCurrency, chinese, showTranscript, showSummary, null, ct);

  internal async Task<LookupVoiceAnswer> QueryVoiceAsync(
    LookupSettings settings, IReadOnlyList<LookupInput> inputs, IReadOnlyList<LookupTurn> previousTurns,
    byte[] audio, string preferredCurrency, bool chinese, Action<string> showTranscript, Action<string> showSummary,
    Action? requireSearch,
    CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    settings = _sharedAccess?.ApplyLookupPreset(settings) ?? settings;
    string? transcript = null;
    var target = preferredCurrency;
    LookupVoiceModelAnswer? combined = null;
    if (QwenLookupClient.SupportsCombinedVoice(settings))
    {
      try
      {
        var direct = await QueryWithConversionAsync(async (reportSummary, reportAmount) =>
        {
          combined = await _qwen.AnswerVoiceAsync(settings, inputs, previousTurns, audio, preferredCurrency, chinese,
            ReportTranscript, reportSummary, reportAmount, ct).ConfigureAwait(false);
          if (combined.NoSpeech)
            return null;

          ReportTranscript(combined.Transcript);
          return transcript is not null && combined is { NeedsPrimary: false, NeedsInternet: false, Answer.Summary.Length: > 0 }
            ? combined.Answer : null;
        }, () => target, menuImage: null, chinese, showSummary, ct).ConfigureAwait(false);

        if (combined is { NoSpeech: true })
          return new LookupVoiceAnswer(null, null);
        if (direct is not null)
          return new LookupVoiceAnswer(transcript, direct);
      }
      catch (LookupException ex) when (ex.MessageKey == "Lookup_CheckModel" && transcript is null && !ct.IsCancellationRequested)
      {
        // Some compatible endpoints accept a transcription request but reject mixed media.
      }
    }

    if (transcript is null)
      ReportTranscript(await _qwen.TranscribeAsync(settings, audio, ct).ConfigureAwait(false));
    if (transcript is null)
      return new LookupVoiceAnswer(null, null);

    var forceSearch = combined?.NeedsInternet == true;
    if (forceSearch)
      requireSearch?.Invoke();
    var answer = await QueryAsync(settings, inputs, previousTurns, transcript, target, chinese, showSummary, forceSearch, ct)
      .ConfigureAwait(false);
    return new LookupVoiceAnswer(transcript, answer);

    void ReportTranscript(string? value)
    {
      if (transcript is not null || string.IsNullOrWhiteSpace(value))
        return;

      ct.ThrowIfCancellationRequested();
      transcript = value;
      target = LookupCurrency.GetExplicitTarget(value) ?? preferredCurrency;
      showTranscript(value);
    }
  }

  internal Task<LookupAnswer> QueryAsync(
    LookupSettings settings, IReadOnlyList<LookupInput> inputs, IReadOnlyList<LookupTurn> previousTurns,
    string? question, string target, bool chinese, Action<string> showSummary, CancellationToken ct) =>
    QueryAsync(settings, inputs, previousTurns, question, target, chinese, showSummary, forceSearch: false, ct);

  internal async Task<LookupAnswer> QueryAsync(
    LookupSettings settings, IReadOnlyList<LookupInput> inputs, IReadOnlyList<LookupTurn> previousTurns,
    string? question, string target, bool chinese, Action<string> showSummary, bool forceSearch, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (question is null && inputs.Count == 1 && inputs[0].Text is { } text &&
        LookupCurrency.ParseSelectedAmount(text) is { } literalAmount)
    {
      var summary = AmountText(literalAmount.Amount, literalAmount.Code, chinese);
      showSummary(summary);
      var rate = literalAmount.Code == target
        ? null
        : await _rates.GetAsync(literalAmount.Code, target, ct).ConfigureAwait(false);
      return AddConversion(new LookupAnswer(summary, LookupCurrency.Describe(literalAmount.Code, chinese)),
        literalAmount, target, chinese, rate);
    }

    var menuImage = question is null && inputs is [{ Image: { } image }] ? image : null;
    var answer = await QueryWithConversionAsync(async (reportSummary, reportAmount) =>
        await _qwen.AnswerAsync(settings, inputs, previousTurns, question, target, chinese,
          reportSummary, reportAmount, forceSearch, ct).ConfigureAwait(false),
      () => target, menuImage, chinese, showSummary, ct).ConfigureAwait(false);
    return answer ?? throw new LookupException("Lookup_NoAnswer");
  }

  private async Task<LookupAnswer?> QueryWithConversionAsync(
    Func<Action<string>, Action<CurrencyAmount>, Task<LookupModelAnswer?>> answerAsync, Func<string> getTarget,
    byte[]? menuImage, bool chinese, Action<string> showSummary, CancellationToken ct)
  {
    using var rateLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var workToken = rateLifetime.Token;
    var progressGate = new object();
    var quotes = new Dictionary<string, Task<LookupRate?>>(StringComparer.Ordinal);
    var summaryReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    (LookupMenuPrice Price, LookupRate Rate)? recognizedPrice = null;
    (CurrencyAmount Amount, LookupRate Rate)? modelRate = null;
    CurrencyAmount? reportedAmount = null;
    string? lastShown = null;
    Task<LookupRate?>? conversion = null;
    var localEvidence = menuImage is not null
      ? Task.Run(() => _readMenuPrice(menuImage, workToken), workToken)
      : null;
    var localPreview = localEvidence is null ? Task.CompletedTask : ShowMenuPriceAsync(localEvidence);

    try
    {
      var modelAnswer = await answerAsync(ShowModelSummary, StartModelConversion).ConfigureAwait(false);
      if (modelAnswer is null)
        return null;

      var answer = new LookupAnswer(modelAnswer.Summary, modelAnswer.Details, modelAnswer.Sources);
      if (modelAnswer.Amount is { } amount)
      {
        var rate = conversion is null ? null : await conversion.ConfigureAwait(false);
        return AddConversion(answer, amount, getTarget(), chinese, rate);
      }

      return localEvidence is null ? answer : await CompleteLocalConversionAsync(answer, localEvidence).ConfigureAwait(false);
    }
    catch (Exception ex) when (!ct.IsCancellationRequested &&
      ex is (LookupException or HttpRequestException or OperationCanceledException))
    {
      lock (progressGate)
      {
        if (recognizedPrice is { } local)
        {
          var summary = summaryReady.Task.IsCompletedSuccessfully ? summaryReady.Task.Result : local.Price.Label;
          if (MatchesMenuPrice(summary, local.Price))
            return AddConversion(new LookupAnswer(summary), local.Price.Amount, getTarget(), chinese, local.Rate);
        }
      }
      throw;
    }
    finally
    {
      rateLifetime.Cancel();
      try
      {
        await Task.WhenAll(localPreview, conversion ?? Task.CompletedTask).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (workToken.IsCancellationRequested)
      {
      }
    }

    void ShowModelSummary(string summary)
    {
      lock (progressGate)
      {
        var target = getTarget();
        if (modelRate is { } fetched && reportedAmount == fetched.Amount)
          ShowIfChanged(AddConversion(new LookupAnswer(summary), fetched.Amount, target, chinese, fetched.Rate).Summary);
        else if (recognizedPrice is { } local && MatchesMenuPrice(summary, local.Price))
          ShowIfChanged(AddConversion(new LookupAnswer(summary), local.Price.Amount, target, chinese, local.Rate).Summary);
        else
          ShowIfChanged(reportedAmount is { } amount && amount.Code != target
            ? LookupCurrency.RemoveEstimatedConversion(summary, target)
            : summary);
        summaryReady.TrySetResult(summary);
      }
    }

    void StartModelConversion(CurrencyAmount amount)
    {
      lock (progressGate)
      {
        var target = getTarget();
        if (reportedAmount != amount)
          modelRate = null;
        reportedAmount = amount;
        conversion = amount.Code == target ? null : FetchAndShowPriceAsync(amount, target);
      }
    }

    async Task<LookupAnswer> CompleteLocalConversionAsync(LookupAnswer answer, Task<LookupMenuPrice?> evidence)
    {
      // The model has already shown its conclusion. Only hold the final update briefly for matching local evidence.
      var target = getTarget();
      try
      {
        var price = await evidence.WaitAsync(LocalEvidenceGrace, ct).ConfigureAwait(false);
        if (price is null || price.Amount.Code == target || !price.IsNamedIn(answer.Summary))
          return answer;

        var rate = await GetQuoteAsync(price.Amount.Code, target).WaitAsync(LocalQuoteGrace, ct).ConfigureAwait(false);
        return rate is null ? answer : AddConversion(answer, price.Amount, target, chinese, rate);
      }
      catch (TimeoutException)
      {
        return answer;
      }
    }

    async Task ShowMenuPriceAsync(Task<LookupMenuPrice?> evidence)
    {
      var target = getTarget();
      var price = await evidence.ConfigureAwait(false);
      if (price is null || price.Amount.Code == target)
        return;

      var rate = await GetQuoteAsync(price.Amount.Code, target).ConfigureAwait(false);
      if (rate is null)
        return;

      lock (progressGate)
      {
        recognizedPrice = (price, rate);
        if (summaryReady.Task.IsCompletedSuccessfully)
        {
          var summary = summaryReady.Task.Result;
          if (MatchesMenuPrice(summary, price))
            ShowIfChanged(AddConversion(new LookupAnswer(summary), price.Amount, target, chinese, rate).Summary);
        }
        else if (reportedAmount is null || reportedAmount == price.Amount)
        {
          ShowIfChanged(AddConversion(new LookupAnswer(price.Label), price.Amount, target, chinese, rate).Summary);
        }
      }
    }

    async Task<LookupRate?> FetchAndShowPriceAsync(CurrencyAmount amount, string target)
    {
      var rate = await GetQuoteAsync(amount.Code, target).ConfigureAwait(false);
      if (rate is not null)
      {
        lock (progressGate)
        {
          if (reportedAmount == amount)
            modelRate = (amount, rate);
        }
        var summary = await summaryReady.Task.WaitAsync(workToken).ConfigureAwait(false);
        lock (progressGate)
        {
          if (reportedAmount == amount)
            ShowIfChanged(AddConversion(new LookupAnswer(summary), amount, target, chinese, rate).Summary);
        }
      }
      return rate;
    }

    Task<LookupRate?> GetQuoteAsync(string code, string target)
    {
      lock (progressGate)
      {
        if (!quotes.TryGetValue(code, out var quote))
          quotes.Add(code, quote = _rates.GetAsync(code, target, workToken));
        return quote;
      }
    }

    bool MatchesMenuPrice(string summary, LookupMenuPrice local) =>
      reportedAmount is null ? local.IsNamedIn(summary) : reportedAmount == local.Amount;

    void ShowIfChanged(string summary)
    {
      if (!workToken.IsCancellationRequested && summary.Length > 0 && summary != lastShown)
      {
        lastShown = summary;
        showSummary(summary);
      }
    }
  }

  internal async Task<LookupAnswer> ConvertAnswerCurrencyAsync(
    LookupAnswer currentAnswer, string newTargetCurrency, bool chinese, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (currentAnswer.Currency is not { } context || !LookupCurrency.IsCode(newTargetCurrency))
      return currentAnswer;

    var target = newTargetCurrency.ToUpperInvariant();
    if (string.Equals(context.TargetCurrency, target, StringComparison.OrdinalIgnoreCase))
      return currentAnswer;

    var baseAnswer = new LookupAnswer(context.BaseSummary, context.BaseDetails, context.BaseSources);
    if (string.Equals(context.OriginalAmount.Code, target, StringComparison.OrdinalIgnoreCase))
    {
      var originalText = AmountText(context.OriginalAmount.Amount, context.OriginalAmount.Code, chinese);
      var summary = string.IsNullOrWhiteSpace(context.BaseSummary) ? originalText : context.BaseSummary;
      return new LookupAnswer(
        summary,
        context.BaseDetails,
        context.BaseSources,
        CurrencyConverted: true,
        Currency: context with { TargetCurrency = target });
    }

    var rate = await _rates.GetAsync(context.OriginalAmount.Code, target, ct).ConfigureAwait(false);
    return AddConversion(baseAnswer, context.OriginalAmount, target, chinese, rate);
  }

  private static LookupAnswer AddConversion(
    LookupAnswer answer, CurrencyAmount amount, string target, bool chinese, LookupRate? quote)
  {
    var details = LookupCurrency.RemoveEstimatedConversion(answer.Details, target);
    var modelSummary = LookupCurrency.RemoveEstimatedConversion(answer.Summary, target);
    var context = new LookupCurrencyContext(amount, target, modelSummary, details, answer.Sources);

    if (amount.Code == target)
      return answer with { CurrencyConverted = true, Currency = context };

    if (quote is null)
    {
      var note = chinese ? "暂时查不到这组货币的汇率。" : "The exchange rate is currently unavailable.";
      var summaryWithoutEstimate = modelSummary.Length == 0 ? AmountText(amount.Amount, amount.Code, chinese) : modelSummary;
      return answer with { Summary = summaryWithoutEstimate, Details = AppendDetail(details, note), Currency = context };
    }

    var from = AmountText(amount.Amount, amount.Code, chinese);
    var value = amount.Amount * quote.Rate;
    var estimate = value is > 0 and < 0.000001m
      ? $"< 0.000001 {LookupCurrency.GetName(target, chinese)}"
      : $"≈ {AmountText(value, target, chinese, round: true)}";
    var conversion = $"{from} {estimate}";
    var separator = chinese ? "，" : " · ";
    var subject = modelSummary.TrimEnd('。', '.', '，', ',', '；', ';', ' ', '：', ':');
    var summary = subject.Length == 0 || subject.Equals(from, StringComparison.Ordinal)
      ? conversion
      : estimate + separator + subject;
    var rate = quote.Rate.ToString("G29", CultureInfo.InvariantCulture);
    var detail = $"{conversion}\n1 {amount.Code} = {rate} {target} ({quote.Date:yyyy-MM-dd})";
    return new LookupAnswer(
      summary, AppendDetail(details, detail), [quote.Source, .. (answer.Sources ?? [])], CurrencyConverted: true, Currency: context);
  }

  private static string AmountText(decimal amount, string code, bool chinese, bool round = false)
  {
    var digits = round && amount >= 0.01m ? "N2" : "#,0.######";
    return $"{amount.ToString(digits, CultureInfo.InvariantCulture)} {LookupCurrency.GetName(code, chinese)}";
  }

  private static string AppendDetail(string existing, string added) =>
    existing.Length == 0 ? added : existing + "\n" + added;
}
