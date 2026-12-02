using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenTranslator.Services;

internal sealed record LookupMenuPrice(string Label, CurrencyAmount Amount)
{
  private const string AmountToken = @"(?<number>[0-9]+(?:(?:[.,]|[ \u00A0\u202F])[0-9]+)*)";
  private const string CodeToken = @"(?<code>[A-Z]{3})";
  private const string SymbolToken = @"(?<symbol>[$€£¥₩฿₹])";
  private const string CurrencyToken = @"(?:" + CodeToken + @"(?:\s*" + SymbolToken + @")?|" +
    SymbolToken + @"(?:\s*" + CodeToken + @")?)";
  private static readonly OcrService Ocr = new();
  private static readonly Regex Price = new(
    $@"(?<![\p{{L}}\d.,])(?:{CurrencyToken}\s*{AmountToken}(?:\s*{CurrencyToken})?|{AmountToken}\s*{CurrencyToken})(?![\p{{L}}\d.,])",
    RegexOptions.CultureInvariant);
  private static readonly Regex LatinDiacritics = new(@"([A-Za-z])\p{M}+", RegexOptions.CultureInvariant);
  private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);
  private IReadOnlyList<string> CompetingLabels { get; init; } = Array.Empty<string>();

  internal static async Task<LookupMenuPrice?> ReadAsync(byte[] image, CancellationToken ct)
  {
    try
    {
      ct.ThrowIfCancellationRequested();
      using var stream = new MemoryStream(image, writable: false);
      using var bitmap = new Bitmap(stream);
      var recognized = await Ocr.RecognizeLinesAsync(bitmap, "en", ct).ConfigureAwait(false);
      var lines = recognized.Where(line => line.Words.Count > 0).Select(line =>
      {
        var bounds = line.Words.Select(word => word.BoundingRect);
        return (line.Text, RectangleF.FromLTRB((float)bounds.Min(rect => rect.X), (float)bounds.Min(rect => rect.Y),
          (float)bounds.Max(rect => rect.Right), (float)bounds.Max(rect => rect.Bottom)));
      }).ToArray();
      return FindFeaturedPrice(lines);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException or NotSupportedException)
    {
      // Local OCR is optional. The same screenshot can still be sent to the model.
      return null;
    }
  }

  internal static LookupMenuPrice? FindFeaturedPrice(IReadOnlyList<(string Text, RectangleF Bounds)> lines)
  {
    var candidates = lines.SelectMany(line => Price.Matches(line.Text).Select(match => (Line: line, Match: match)))
      .OrderByDescending(candidate => candidate.Line.Bounds.Height)
      .ToArray();
    if (candidates.Length == 0 || candidates[0].Line.Bounds.Height <= 0 ||
        (candidates.Length > 1 && candidates[0].Line.Bounds.Height < candidates[1].Line.Bounds.Height * 1.25f))
      return null;

    var (line, match) = candidates[0];
    var beforePrice = line.Text.AsSpan(0, match.Index).TrimEnd();
    if (beforePrice.Length > 0 && beforePrice[^1] is '-' or '+' or '−' or '－' or '＋')
      return null;

    var amount = ParsePrice(match);
    var label = ReadLabel(line, match, lines);
    if (amount is null || !IsLabel(label))
      return null;

    var name = NormalizeLabel(label);
    var competingNames = candidates.Skip(1)
      .Select(candidate => NormalizeLabel(ReadLabel(candidate.Line, candidate.Match, lines)))
      .Where(other => ContainsWholeLabel(other, name))
      .Distinct(StringComparer.Ordinal)
      .ToArray();
    if (competingNames.Contains(name, StringComparer.Ordinal))
      return null;

    return competingNames.Length == 0
      ? new LookupMenuPrice(label, amount)
      : new LookupMenuPrice(label, amount) { CompetingLabels = competingNames };
  }

  internal bool IsNamedIn(string summary)
  {
    var comparable = NormalizeLabel(summary);
    return ContainsWholeLabel(comparable, NormalizeLabel(Label)) &&
      !CompetingLabels.Any(other => ContainsWholeLabel(comparable, other));
  }

  private static string ReadLabel((string Text, RectangleF Bounds) line, Match match,
    IReadOnlyList<(string Text, RectangleF Bounds)> lines)
  {
    var label = TrimLabel(line.Text[..match.Index]);
    var suffix = TrimLabel(line.Text[(match.Index + match.Length)..]);
    if (label.Length > 0 || suffix.Length > 0)
      return label.Length == 0 ? suffix : suffix.Length == 0 ? label : string.Empty;

    // OCR can return the name and a right-aligned price in separate columns.
    var aligned = lines.Where(other => other.Bounds.Right <= line.Bounds.Left &&
        IsOnSameRow(other.Bounds, line.Bounds) && !Price.IsMatch(other.Text))
      .Select(other => TrimLabel(other.Text))
      .Where(IsLabel)
      .Take(2)
      .ToArray();
    return aligned is [var only] ? only : string.Empty;
  }

  private static CurrencyAmount? ParsePrice(Match token)
  {
    var codes = token.Groups["code"].Captures.Select(capture => capture.Value).Distinct(StringComparer.Ordinal).ToArray();
    var symbols = token.Groups["symbol"].Captures.Select(capture => capture.Value[0]).Distinct().ToArray();
    if (codes.Length > 1 || symbols.Length > 1)
      return null;

    var number = token.Groups["number"].Value;
    if (symbols is [])
      return LookupCurrency.ParseSelectedAmount(token.Value);
    if (codes is [var explicitCode])
      return AllowsSymbol(symbols[0], explicitCode) ? LookupCurrency.ParseSelectedAmount($"{explicitCode} {number}") : null;
    return GetSymbolCode(symbols[0]) is { } code ? LookupCurrency.ParseDisplayedAmount(code, number) : null;
  }

  private static string? GetSymbolCode(char symbol) => symbol switch
  {
    '€' => "EUR",
    '฿' => "THB",
    '₹' => "INR",
    _ => null,
  };

  private static bool AllowsSymbol(char symbol, string code) => symbol switch
  {
    '$' => code is "ARS" or "AUD" or "CAD" or "HKD" or "MXN" or "NZD" or "SGD" or "TWD" or "USD",
    '£' => code is "GBP" or "EGP" or "FKP" or "GIP" or "LBP" or "SHP" or "SYP",
    '¥' => code is "CNY" or "JPY",
    '₩' => code is "KRW" or "KPW",
    _ => GetSymbolCode(symbol) == code,
  };

  private static string NormalizeLabel(string text)
  {
    var folded = LatinDiacritics.Replace(text.Normalize(NormalizationForm.FormD), "$1");
    return Whitespace.Replace(folded, " ").Trim().Normalize(NormalizationForm.FormC).ToUpperInvariant();
  }

  private static bool ContainsWholeLabel(string text, string label)
  {
    if (label.Length == 0)
      return false;

    for (var start = text.IndexOf(label, StringComparison.Ordinal); start >= 0;
      start = text.IndexOf(label, start + 1, StringComparison.Ordinal))
    {
      var end = start + label.Length;
      if ((start == 0 || !JoinsLabel(text[start - 1], label[0])) &&
          (end == text.Length || !JoinsLabel(label[^1], text[end])))
        return true;
    }

    return false;
  }

  private static bool JoinsLabel(char left, char right) =>
    char.IsLetterOrDigit(left) && char.IsLetterOrDigit(right) &&
    (char.IsDigit(left) || char.IsDigit(right) || IsCjk(left) == IsCjk(right));

  private static bool IsCjk(char character) => character is >= '\u3040' and <= '\u30FF' or
    >= '\u3400' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF';

  private static string TrimLabel(string text) => text.Trim().Trim(' ', ':', '.', '·', '-', '_', '…');

  private static bool IsLabel(string text) => text.Length <= 65 && text.Count(char.IsLetter) >= 4;

  private static bool IsOnSameRow(RectangleF left, RectangleF right)
  {
    var overlap = Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top);
    return left.Height > 0 && overlap >= Math.Min(left.Height, right.Height) * 0.5f;
  }
}
