using System.Globalization;
using System.Net.Http;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

internal sealed class LookupQueryService
{
  private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
  {
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    AllowAutoRedirect = false,
    AutomaticDecompression = System.Net.DecompressionMethods.All,
  });

  private readonly QwenLookupClient _qwen;
  private readonly LookupExchangeRates _rates;

  internal LookupQueryService(HttpClient? client = null)
  {
    _qwen = new QwenLookupClient(client ?? SharedClient);
    _rates = new LookupExchangeRates(client ?? SharedClient);
  }

  internal void ValidateVoiceConfiguration(LookupSettings settings) => _qwen.ValidateConfiguration(settings);

  internal Task<string> TranscribeAsync(LookupSettings settings, byte[] audio, CancellationToken ct) =>
    _qwen.TranscribeAsync(settings, audio, ct);

  internal async Task<LookupAnswer> QueryAsync(
    LookupSettings settings, IReadOnlyList<LookupInput> inputs, IReadOnlyList<LookupTurn> previousTurns,
    string? question, string target, bool chinese, Action<string> showSummary, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (question is null && inputs.Count == 1 && inputs[0].Text is { } text &&
        LookupCurrency.ParseSelectedAmount(text) is { } literalAmount)
    {
      var summary = AmountText(literalAmount.Amount, literalAmount.Code, chinese);
      showSummary(summary);
      return await ConvertAsync(
        new LookupAnswer(summary, LookupCurrency.Describe(literalAmount.Code, chinese)),
        literalAmount, target, chinese, ct).ConfigureAwait(false);
    }

    var modelAnswer = await _qwen.AnswerAsync(settings, inputs, previousTurns, question, target, chinese, showSummary, ct)
      .ConfigureAwait(false);
    var answer = new LookupAnswer(modelAnswer.Summary, modelAnswer.Details, modelAnswer.Sources);
    return modelAnswer.Amount is null
      ? answer
      : await ConvertAsync(answer, modelAnswer.Amount, target, chinese, ct).ConfigureAwait(false);
  }

  private async Task<LookupAnswer> ConvertAsync(
    LookupAnswer answer, CurrencyAmount amount, string target, bool chinese, CancellationToken ct)
  {
    if (amount.Code == target)
      return answer with { CurrencyConverted = true };

    var quote = await _rates.GetAsync(amount.Code, target, ct).ConfigureAwait(false);
    if (quote is null)
    {
      var note = chinese ? "暂时查不到这组货币的汇率。" : "The exchange rate is currently unavailable.";
      return answer with { Details = AppendDetail(answer.Details, note) };
    }

    var from = AmountText(amount.Amount, amount.Code, chinese);
    var value = amount.Amount * quote.Rate;
    var estimate = value is > 0 and < 0.000001m
      ? $"< 0.000001 {LookupCurrency.GetName(target, chinese)}"
      : $"≈ {AmountText(value, target, chinese, round: true)}";
    var conversion = $"{from} {estimate}";
    var separator = chinese ? "，" : " · ";
    var subject = answer.Summary.TrimEnd('。', '.', '，', ',', '；', ';', ' ', '：', ':');
    var summary = subject.Equals(from, StringComparison.Ordinal) ? conversion : subject + separator + estimate;
    var rate = quote.Rate.ToString("G29", CultureInfo.InvariantCulture);
    var detail = $"{conversion}\n1 {amount.Code} = {rate} {target} ({quote.Date:yyyy-MM-dd})";
    return new LookupAnswer(
      summary, AppendDetail(answer.Details, detail), [quote.Source, .. (answer.Sources ?? [])], CurrencyConverted: true);
  }

  private static string AmountText(decimal amount, string code, bool chinese, bool round = false)
  {
    var digits = round && amount >= 0.01m ? "N2" : "#,0.######";
    return $"{amount.ToString(digits, CultureInfo.InvariantCulture)} {LookupCurrency.GetName(code, chinese)}";
  }

  private static string AppendDetail(string existing, string added) =>
    existing.Length == 0 ? added : existing + "\n" + added;
}
