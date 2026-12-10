using System.Drawing;
using System.Windows.Media.Imaging;

namespace ScreenTranslator.Services;

internal sealed record LookupInput(string? Text, byte[]? Image = null, string? MediaType = null);
internal sealed record LookupScreenshot(Rectangle Bounds, BitmapSource Image);
internal sealed record LookupTurn(string Question, string Summary);
internal sealed record LookupSource(string Title, Uri Url);

internal sealed record LookupCurrencyContext(
  CurrencyAmount OriginalAmount,
  string TargetCurrency,
  string BaseSummary,
  string BaseDetails,
  IReadOnlyList<LookupSource>? BaseSources);

internal sealed record LookupAnswer(
  string Summary,
  string Details = "",
  IReadOnlyList<LookupSource>? Sources = null,
  bool CurrencyConverted = false,
  LookupCurrencyContext? Currency = null);

internal sealed record LookupVoiceAnswer(string? Transcript, LookupAnswer? Answer);

internal sealed record LookupHistoryEntry(
  DateTimeOffset Timestamp,
  string InputLabel,
  string? Question,
  LookupAnswer Answer,
  IReadOnlyList<LookupInput> Inputs);

internal sealed class LookupException(string messageKey) : Exception(messageKey)
{
  public string MessageKey { get; } = messageKey;
}
