using System.Collections.Frozen;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace ScreenTranslator.Services;

internal interface IRapidOcrEngine
{
  bool IsReady { get; }
  string? TryRecognize(Bitmap bitmap, CancellationToken ct);
}

public sealed class OcrService
{
  private const int RetryMinWidthPx = 220;
  private const int RetryMinHeightPx = 72;
  private const int RetryMaxScale = 4;
  private const int RetryPaddingPx = 12;
  private const int PreparedMaxDimensionPx = 3200;
  private const int Scale3ThresholdWidthPx = 900;
  private const int Scale3ThresholdHeightPx = 500;
  private const int Scale2ThresholdWidthPx = 1600;
  private const int Scale2ThresholdHeightPx = 1000;

  private const string CjkCharClass = @"\u4E00-\u9FFF\u3400-\u4DBF\u3040-\u30FF\uAC00-\uD7AF\uF900-\uFAFF";
  private const string CjkPunctClass = @"，。！？；：、“”‘’（）【】《》—…·、";

  private static readonly Regex SpaceBetweenCjk = new(
    $"(?<=[{CjkCharClass}])[ \\t]+(?=[{CjkCharClass}])",
    RegexOptions.Compiled);

  private static readonly Regex SpaceBeforeCjkPunct = new(
    $"(?<=[{CjkCharClass}{CjkPunctClass}\\w])[ \\t]+(?=[{CjkPunctClass}])",
    RegexOptions.Compiled);

  private static readonly Regex SpaceAfterCjkPunct = new(
    $"(?<=[{CjkPunctClass}])[ \\t]+(?=[{CjkCharClass}{CjkPunctClass}\\w/])",
    RegexOptions.Compiled);

  private static readonly Regex SpaceAroundSlashNearCjk = new(
    $"(?<=[{CjkCharClass}])[ \\t]+(?=/)|(?<=/)[ \\t]+(?=[{CjkCharClass}])",
    RegexOptions.Compiled);

  internal static OcrService Shared { get; } = new();

  private readonly Dictionary<string, OcrEngine> _engines = new(StringComparer.OrdinalIgnoreCase);
  private readonly object _lock = new();
  private readonly IRapidOcrEngine? _rapidOcr;
  private OcrEngine? _fallback;

  public OcrService()
    : this(RapidOcrEngineService.Shared)
  {
  }

  internal OcrService(IRapidOcrEngine? rapidOcr)
  {
    _rapidOcr = rapidOcr;
  }

  private static readonly string[] AutoFallbackLanguages =
  [
    "zh-Hans",
    "zh-Hant",
    "ja-JP",
    "ko-KR",
    "en",
  ];

  private static readonly FrozenDictionary<string, string> LanguageMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
  {
    ["zh"] = "zh-Hans",
    ["zh-CN"] = "zh-Hans",
    ["zh-Hans"] = "zh-Hans",
    ["zh-CHS"] = "zh-Hans",
    ["zh-TW"] = "zh-Hant",
    ["zh-Hant"] = "zh-Hant",
    ["zh-CHT"] = "zh-Hant",
    ["ja"] = "ja-JP",
    ["ko"] = "ko-KR",
    ["fr"] = "fr-FR",
    ["de"] = "de-DE",
    ["es"] = "es-ES",
    ["it"] = "it-IT",
    ["ru"] = "ru-RU",
    ["pt"] = "pt-BR",
    ["ar"] = "ar-SA",
    ["hi"] = "hi-IN",
    ["id"] = "id-ID",
    ["th"] = "th-TH",
    ["vi"] = "vi-VN",
  }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

  public async Task<string> RecognizeAsync(Bitmap bitmap, string? languageTag, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();

    var tag = NormalizeLanguage(languageTag);

    if (_rapidOcr is { IsReady: true } && ShouldUseRapidOcr(tag))
    {
      try
      {
        // Pass the original bitmap directly to RapidOCR to avoid an extra full-image EnsureBgra32 copy.
        var rapidText = await Task.Run(() => _rapidOcr.TryRecognize(bitmap, ct), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(rapidText))
          return rapidText;
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch
      {
        // Fall back to Windows OCR if ONNX runtime or model load fails.
      }
    }

    using var converted = EnsureBgra32(bitmap);

    // Upscale and pad desktop-DPI captures first: Windows.Media.Ocr drops edge characters
    // and frequently misreads 1x small CJK/UI fonts without border padding and upscaling.
    using var preparedBitmap = CreatePreparedBitmap(converted);
    using var preparedSoftwareBitmap = ToSoftwareBitmap(preparedBitmap);
    var preparedText = await RecognizeWithLanguageAsync(preparedSoftwareBitmap, tag, ct);
    if (!string.IsNullOrWhiteSpace(preparedText))
      return preparedText;

    ct.ThrowIfCancellationRequested();
    if (converted.Width > OcrEngine.MaxImageDimension || converted.Height > OcrEngine.MaxImageDimension)
      return string.Empty;

    using var rawSoftwareBitmap = ToSoftwareBitmap(converted);
    var rawText = await RecognizeWithLanguageAsync(rawSoftwareBitmap, tag, ct);
    if (!string.IsNullOrWhiteSpace(rawText) || !ShouldRetryWithEnhancedBitmap(converted))
      return rawText;

    using var enhancedBitmap = CreateEnhancedRetryBitmap(converted);
    using var enhancedSoftwareBitmap = ToSoftwareBitmap(enhancedBitmap);
    return await RecognizeWithLanguageAsync(enhancedSoftwareBitmap, tag, ct);
  }

  internal async Task<IReadOnlyList<OcrLine>> RecognizeLinesAsync(Bitmap bitmap, string languageTag, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (!TryGetEngine(languageTag, out var engine))
      return [];

    using var converted = EnsureBgra32(bitmap);
    using var softwareBitmap = ToSoftwareBitmap(converted);
    var result = await engine.RecognizeAsync(softwareBitmap).AsTask(ct).ConfigureAwait(false);
    return result.Lines;
  }

  private async Task<string> RecognizeWithLanguageAsync(SoftwareBitmap softwareBitmap, string? languageTag, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (IsAuto(languageTag))
      return await RecognizeAutoAsync(softwareBitmap, ct);

    var engine = GetEngine(languageTag);
    var result = await engine.RecognizeAsync(softwareBitmap);
    return ExtractText(result);
  }

  private async Task<string> RecognizeAutoAsync(SoftwareBitmap softwareBitmap, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();

    using var sharedBitmap = SoftwareBitmap.Copy(softwareBitmap);

    var primary = GetFallbackEngine();
    var primaryResult = await primary.RecognizeAsync(sharedBitmap);
    var primaryText = ExtractText(primaryResult);
    if (!string.IsNullOrWhiteSpace(primaryText))
      return primaryText;

    foreach (var lang in AutoFallbackLanguages)
    {
      ct.ThrowIfCancellationRequested();
      if (!TryGetEngine(lang, out var engine))
        continue;

      var result = await engine.RecognizeAsync(sharedBitmap);
      var text = ExtractText(result);
      if (!string.IsNullOrWhiteSpace(text))
        return text;
    }

    return string.Empty;
  }

  private OcrEngine GetEngine(string? languageTag)
  {
    var tag = NormalizeLanguage(languageTag);
    if (IsAuto(tag))
      return GetFallbackEngine();

    lock (_lock)
    {
      if (_engines.TryGetValue(tag, out var cached))
        return cached;

      var engine = OcrEngine.TryCreateFromLanguage(new Language(tag));
      if (engine is not null)
      {
        _engines[tag] = engine;
        return engine;
      }
    }

    // Requested OCR language pack is not installed on this Windows machine.
    // Gracefully fall back to an installed system OCR engine (e.g. zh-Hans also recognizes Latin/English text)
    // rather than failing outright.
    return GetFallbackEngine();
  }

  private static string NormalizeLanguage(string? tag)
  {
    if (string.IsNullOrWhiteSpace(tag))
      return "auto";

    tag = tag.Trim();
    return LanguageMap.TryGetValue(tag, out var mapped) ? mapped : tag;
  }

  private static bool IsAuto(string? tag) =>
    string.IsNullOrWhiteSpace(tag) || string.Equals(tag, "auto", StringComparison.OrdinalIgnoreCase);

  internal static bool ShouldUseRapidOcr(string? normalizedTag)
  {
    if (IsAuto(normalizedTag))
      return true;

    return normalizedTag!.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
           normalizedTag.StartsWith("en", StringComparison.OrdinalIgnoreCase) ||
           normalizedTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
  }

  private OcrEngine GetFallbackEngine()
  {
    if (_fallback is not null)
      return _fallback;

    var engine = OcrEngine.TryCreateFromUserProfileLanguages()
      ?? OcrEngine.TryCreateFromLanguage(new Language("en"));

    if (engine is null)
    {
      foreach (var available in OcrEngine.AvailableRecognizerLanguages)
      {
        engine = OcrEngine.TryCreateFromLanguage(available);
        if (engine is not null)
          break;
      }
    }

    return _fallback = engine
      ?? throw new InvalidOperationException("Failed to create OCR engine. No Windows OCR language pack is installed.");
  }

  private bool TryGetEngine(string? languageTag, out OcrEngine engine)
  {
    engine = default!;
    var tag = NormalizeLanguage(languageTag);
    if (IsAuto(tag))
    {
      engine = GetFallbackEngine();
      return true;
    }

    lock (_lock)
    {
      if (_engines.TryGetValue(tag, out var cached))
      {
        engine = cached;
        return true;
      }

      var created = OcrEngine.TryCreateFromLanguage(new Language(tag));
      if (created is null)
        return false;

      _engines[tag] = created;
      engine = created;
      return true;
    }
  }

  private static Bitmap EnsureBgra32(Bitmap src)
  {
    if (src.PixelFormat == PixelFormat.Format32bppPArgb || src.PixelFormat == PixelFormat.Format32bppArgb)
      return (Bitmap)src.Clone();

    var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppPArgb);
    using var g = Graphics.FromImage(bmp);
    g.DrawImage(src, 0, 0, src.Width, src.Height);
    return bmp;
  }

  internal static bool ShouldRetryWithEnhancedBitmap(Bitmap bitmap)
  {
    return bitmap.Width < RetryMinWidthPx || bitmap.Height < RetryMinHeightPx;
  }

  internal static Bitmap CreatePreparedBitmap(Bitmap src)
  {
    var maxAllowed = (int)Math.Min(PreparedMaxDimensionPx, OcrEngine.MaxImageDimension);
    int targetWidth;
    int targetHeight;
    int padding;

    if (src.Width > maxAllowed || src.Height > maxAllowed)
    {
      // Downscale oversized full-screen / multi-monitor captures so Windows.Media.Ocr stays within MaxImageDimension.
      var ratio = Math.Min((double)maxAllowed / src.Width, (double)maxAllowed / src.Height);
      targetWidth = Math.Max(1, (int)Math.Floor(src.Width * ratio));
      targetHeight = Math.Max(1, (int)Math.Floor(src.Height * ratio));
      padding = 0;
    }
    else
    {
      var desiredScale = GetPreparedScale(src.Width, src.Height);
      var scale = desiredScale;
      while (scale > 1 &&
             ((src.Width * scale) + 48 > maxAllowed || (src.Height * scale) + 48 > maxAllowed))
      {
        scale--;
      }

      padding = Math.Clamp(12 * scale, 16, 36);
      if ((src.Width * scale) + (padding * 2) > maxAllowed || (src.Height * scale) + (padding * 2) > maxAllowed)
      {
        padding = 0;
      }

      targetWidth = src.Width * scale;
      targetHeight = src.Height * scale;
    }

    var width = targetWidth + (padding * 2);
    var height = targetHeight + (padding * 2);
    var background = EstimatePaddingColor(src);

    var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
    using var g = Graphics.FromImage(bmp);
    g.Clear(background);
    g.CompositingQuality = CompositingQuality.HighQuality;
    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.SmoothingMode = SmoothingMode.HighQuality;
    g.DrawImage(src, new Rectangle(padding, padding, targetWidth, targetHeight));
    return bmp;
  }

  internal static Bitmap CreateEnhancedRetryBitmap(Bitmap src)
  {
    var scale = GetRetryScale(src.Width, src.Height);
    var padding = Math.Max(RetryPaddingPx, Math.Min(src.Width, src.Height) / 3);
    var width = (src.Width * scale) + (padding * 2);
    var height = (src.Height * scale) + (padding * 2);
    var background = EstimatePaddingColor(src);

    var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
    using var g = Graphics.FromImage(bmp);
    g.Clear(background);
    g.CompositingQuality = CompositingQuality.HighQuality;
    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.SmoothingMode = SmoothingMode.HighQuality;
    g.DrawImage(src, new Rectangle(padding, padding, src.Width * scale, src.Height * scale));

    return bmp;
  }

  private static int GetPreparedScale(int width, int height)
  {
    if (width < RetryMinWidthPx || height < RetryMinHeightPx)
      return GetRetryScale(width, height);
    if (width <= Scale3ThresholdWidthPx && height <= Scale3ThresholdHeightPx)
      return 3;
    if (width <= Scale2ThresholdWidthPx && height <= Scale2ThresholdHeightPx)
      return 2;
    return 1;
  }

  private static int GetRetryScale(int width, int height)
  {
    var scaleForWidth = (int)Math.Ceiling((double)RetryMinWidthPx / Math.Max(1, width));
    var scaleForHeight = (int)Math.Ceiling((double)RetryMinHeightPx / Math.Max(1, height));
    return Math.Clamp(Math.Max(2, Math.Max(scaleForWidth, scaleForHeight)), 2, RetryMaxScale);
  }

  private static Color EstimatePaddingColor(Bitmap src)
  {
    var maxX = Math.Max(0, src.Width - 1);
    var maxY = Math.Max(0, src.Height - 1);
    var midX = maxX / 2;
    var midY = maxY / 2;

    var samples = new[]
    {
      src.GetPixel(0, 0),
      src.GetPixel(midX, 0),
      src.GetPixel(maxX, 0),
      src.GetPixel(0, midY),
      src.GetPixel(maxX, midY),
      src.GetPixel(0, maxY),
      src.GetPixel(midX, maxY),
      src.GetPixel(maxX, maxY),
    };

    var rValues = samples.Select(c => c.R).OrderBy(v => v).ToArray();
    var gValues = samples.Select(c => c.G).OrderBy(v => v).ToArray();
    var bValues = samples.Select(c => c.B).OrderBy(v => v).ToArray();
    var mid = samples.Length / 2;
    return Color.FromArgb(255, rValues[mid], gValues[mid], bValues[mid]);
  }

  internal static string NormalizeOcrText(string text)
  {
    if (string.IsNullOrWhiteSpace(text))
      return string.Empty;

    var cleaned = SpaceBetweenCjk.Replace(text, string.Empty);
    cleaned = SpaceBeforeCjkPunct.Replace(cleaned, string.Empty);
    cleaned = SpaceAfterCjkPunct.Replace(cleaned, string.Empty);
    cleaned = SpaceAroundSlashNearCjk.Replace(cleaned, string.Empty);
    return cleaned.Trim();
  }

  private static string ExtractText(OcrResult result)
  {
    if (result.Lines is not { Count: > 0 })
      return NormalizeOcrText(result.Text ?? string.Empty);

    var builder = new StringBuilder();
    for (var i = 0; i < result.Lines.Count; i++)
    {
      var lineText = NormalizeOcrText(result.Lines[i]?.Text ?? string.Empty);
      if (string.IsNullOrWhiteSpace(lineText))
        continue;

      if (builder.Length > 0)
        builder.AppendLine();

      builder.Append(lineText);
    }

    return builder.Length > 0
      ? builder.ToString()
      : NormalizeOcrText(result.Text ?? string.Empty);
  }

  private static SoftwareBitmap ToSoftwareBitmap(Bitmap bmp)
  {
    var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
    var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
    try
    {
      int bytes = Math.Abs(data.Stride) * data.Height;
      var buffer = new byte[bytes];
      Marshal.Copy(data.Scan0, buffer, 0, bytes);

      var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied);
      sb.CopyFromBuffer(buffer.AsBuffer());
      return sb;
    }
    finally
    {
      bmp.UnlockBits(data);
    }
  }
}
