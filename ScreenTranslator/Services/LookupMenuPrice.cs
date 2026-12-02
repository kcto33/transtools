using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ScreenTranslator.Services;

internal sealed record LookupMenuPrice(string Label, CurrencyAmount Amount)
{
  private static readonly OcrService Ocr = new();
  private static readonly Regex Price = new(
    @"(?<![\p{L}\d.,])(?:[A-Z]{3}\s*[0-9]+(?:[.,][0-9]+)*|[0-9]+(?:[.,][0-9]+)*\s*[A-Z]{3}|[€£₩฿₹]\s*[0-9]+(?:[.,][0-9]+)*|[0-9]+(?:[.,][0-9]+)*\s*[€£₩฿₹])(?![\p{L}\d.,])",
    RegexOptions.CultureInvariant);
  private static readonly Regex DecimalComma = new(@"^\d+,\d{1,2}$", RegexOptions.CultureInvariant);
  private static readonly Regex IsoDecimalComma = new(@"(?<=\d),(?=\d{1,2}(?:\s|[A-Z]{3}|$))", RegexOptions.CultureInvariant);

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
    var prices = lines.SelectMany(line => Price.Matches(line.Text)
        .Select(match => (Line: line, Match: match, Amount: ParsePrice(match.Value))))
      .Where(price => price.Amount is not null)
      .OrderByDescending(price => price.Line.Bounds.Height)
      .Take(2)
      .ToArray();
    if (prices.Length == 0 || prices[0].Line.Bounds.Height <= 0 ||
        (prices.Length == 2 && prices[0].Line.Bounds.Height < prices[1].Line.Bounds.Height * 1.25f))
      return null;

    var (line, match, amount) = prices[0];
    var label = TrimLabel(line.Text[..match.Index]);
    var suffix = TrimLabel(line.Text[(match.Index + match.Length)..]);
    if (label.Length == 0)
      label = suffix;
    else if (suffix.Length > 0)
      return null;

    if (label.Length == 0)
    {
      // OCR can return the name and a right-aligned price in separate columns.
      label = lines.Where(other => other.Bounds.Right <= line.Bounds.Left &&
          IsOnSameRow(other.Bounds, line.Bounds) && !Price.IsMatch(other.Text))
        .OrderByDescending(other => other.Bounds.Right)
        .Select(other => TrimLabel(other.Text))
        .FirstOrDefault() ?? string.Empty;
    }

    return amount is not null && label.Count(char.IsLetter) >= 4 && label.Length <= 65
      ? new LookupMenuPrice(label, amount)
      : null;
  }

  internal bool IsNamedIn(string summary) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(
    summary, Label, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

  private static CurrencyAmount? ParsePrice(string token)
  {
    var trimmed = token.Trim().Replace('\u00A0', ' ').Replace('\u202F', ' ');
    if (trimmed.Length < 2)
      return null;

    var code = TryMapSymbol(trimmed[0]);
    string amountText;
    if (code is not null)
    {
      amountText = trimmed[1..].Trim();
    }
    else if ((code = TryMapSymbol(trimmed[^1])) is not null)
    {
      amountText = trimmed[..^1].Trim();
    }
    else
    {
      var direct = LookupCurrency.ParseSelectedAmount(trimmed);
      if (direct is not null)
        return direct;

      // Support European decimal commas like "EUR 12,50" or "12,50 EUR".
      var normalized = IsoDecimalComma.Replace(trimmed, ".");
      return normalized == trimmed ? null : LookupCurrency.ParseSelectedAmount(normalized);
    }

    if (DecimalComma.IsMatch(amountText))
      amountText = amountText.Replace(',', '.');
    return LookupCurrency.ParseAmount(code, amountText);
  }

  private static string? TryMapSymbol(char symbol) => symbol switch
  {
    '€' => "EUR",
    '£' => "GBP",
    '₩' => "KRW",
    '฿' => "THB",
    '₹' => "INR",
    _ => null,
  };

  private static string TrimLabel(string text) => text.Trim().Trim(' ', ':', '.', '·', '-', '_', '…');

  private static bool IsOnSameRow(RectangleF left, RectangleF right)
  {
    var overlap = Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top);
    return left.Height > 0 && overlap >= Math.Min(left.Height, right.Height) * 0.5f;
  }
}
