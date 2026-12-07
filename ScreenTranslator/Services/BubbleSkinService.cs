using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Models;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brush = System.Windows.Media.Brush;
using WpfFontFamily = System.Windows.Media.FontFamily;

namespace ScreenTranslator.Services;

public static class BubbleSkinService
{
  public const int MaxImageBytes = 4 * 1024 * 1024;
  public const int MaxSkinBytes = 6 * 1024 * 1024;
  private const int MaxImageDimension = 4096;
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
  };
  private static readonly object ImageCacheLock = new();
  private static string? _cachedImageData;
  private static BitmapSource? _cachedImage;

  public static List<BubbleSkin> GetBuiltInSkins() =>
  [
    new() { Name = LocalizationService.GetString("Skin_Default", "Classic"), Appearance = new() },
    new()
    {
      Name = LocalizationService.GetString("Skin_Dark", "Midnight"),
      Appearance = new() { BackgroundColor = "#242833", TextColor = "#F4F6FA", BorderColor = "#596174", CornerRadius = 12, Padding = 16 },
    },
    new()
    {
      Name = LocalizationService.GetString("Skin_Green", "Mint"),
      Appearance = new() { BackgroundColor = "#EDF7EF", TextColor = "#183D29", BorderColor = "#A8CFB5", CornerRadius = 16, Padding = 16 },
    },
  ];

  public static BubbleSettings CloneAppearance(BubbleSettings source) => new()
  {
    BackgroundColor = source.BackgroundColor,
    TextColor = source.TextColor,
    BorderColor = source.BorderColor,
    FontFamily = source.FontFamily,
    FontSize = source.FontSize,
    CornerRadius = source.CornerRadius,
    Padding = source.Padding,
    MaxWidthRatio = source.MaxWidthRatio,
    BackgroundImageBase64 = source.BackgroundImageBase64,
    BackgroundImageOpacity = source.BackgroundImageOpacity,
  };

  public static BubbleSkin CloneSkin(BubbleSkin source) => new()
  {
    Version = source.Version,
    Name = source.Name,
    Appearance = CloneAppearance(source.Appearance),
  };

  public static bool Matches(BubbleSettings a, BubbleSettings b) =>
    string.Equals(a.BackgroundColor, b.BackgroundColor, StringComparison.OrdinalIgnoreCase) &&
    string.Equals(a.TextColor, b.TextColor, StringComparison.OrdinalIgnoreCase) &&
    string.Equals(a.BorderColor, b.BorderColor, StringComparison.OrdinalIgnoreCase) &&
    string.Equals(a.FontFamily, b.FontFamily, StringComparison.OrdinalIgnoreCase) &&
    a.FontSize == b.FontSize && a.CornerRadius == b.CornerRadius &&
    a.Padding == b.Padding && a.MaxWidthRatio == b.MaxWidthRatio &&
    a.BackgroundImageBase64 == b.BackgroundImageBase64 && a.BackgroundImageOpacity == b.BackgroundImageOpacity;

  public static WpfFontFamily CreateFontFamily(string? fontFamily)
  {
    var name = string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily.Trim();
    if (!name.Contains(',', StringComparison.Ordinal) &&
        !name.Equals("Microsoft YaHei UI", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("Microsoft YaHei", StringComparison.OrdinalIgnoreCase))
    {
      name = $"{name}, Microsoft YaHei UI";
    }

    return new WpfFontFamily(name);
  }

  public static void ValidateSkin(BubbleSkin skin)
  {
    if (skin.Version != 1)
      throw Invalid("Skin_ErrorVersion", "This skin version is not supported.");
    if (string.IsNullOrWhiteSpace(skin.Name) || skin.Name.Trim().Length > 60)
      throw Invalid("Skin_ErrorName", "Enter a skin name of 1–60 characters.");
    ValidateAppearance(skin.Appearance);
  }

  public static void ValidateAppearance(BubbleSettings appearance)
  {
    if (appearance is null || !IsColor(appearance.BackgroundColor) || !IsColor(appearance.TextColor) || !IsColor(appearance.BorderColor))
      throw Invalid("Skin_ErrorColors", "Enter valid background, text and border colors.");
    if (string.IsNullOrWhiteSpace(appearance.FontFamily) || appearance.FontFamily.Length > 100 ||
        appearance.FontFamily.IndexOfAny([':', '/', '\\', '#']) >= 0)
      throw Invalid("Skin_ErrorFont", "Enter a system font family name.");
    if (!InRange(appearance.FontSize, 10, 24) || !InRange(appearance.CornerRadius, 0, 20) ||
        !InRange(appearance.Padding, 4, 24) || !InRange(appearance.MaxWidthRatio, 0.2, 0.8) ||
        !InRange(appearance.BackgroundImageOpacity, 0, 1))
      throw Invalid("Skin_ErrorSize", "Skin sizes or image opacity are out of range.");
    if (!string.IsNullOrEmpty(appearance.BackgroundImageBase64))
      LoadImage(appearance.BackgroundImageBase64);
  }

  public static string Serialize(BubbleSkin skin)
  {
    ValidateSkin(skin);
    return JsonSerializer.Serialize(skin, JsonOptions);
  }

  public static BubbleSkin Deserialize(string json)
  {
    if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxSkinBytes)
      throw Invalid("Skin_ErrorFileSize", "Skin files must be no larger than 6 MB.");
    try
    {
      var skin = JsonSerializer.Deserialize<BubbleSkin>(json, JsonOptions);
      if (skin is null)
        throw new JsonException();
      ValidateSkin(skin);
      skin.Name = skin.Name.Trim();
      return skin;
    }
    catch (JsonException)
    {
      throw Invalid("Skin_ErrorFormat", "Invalid skin file. Choose a bubble skin JSON file.");
    }
  }

  public static async Task<BubbleSkin> ImportAsync(string path, CancellationToken ct = default)
  {
    var bytes = await ReadFileAsync(path, MaxSkinBytes, ct);
    return await Task.Run(() => Deserialize(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')), ct);
  }

  public static async Task<string> ImportImageAsync(string path, CancellationToken ct = default)
  {
    var bytes = await ReadFileAsync(path, MaxImageBytes, ct);
    return await Task.Run(() =>
    {
      var data = Convert.ToBase64String(bytes);
      LoadImage(data);
      return data;
    }, ct);
  }

  public static Brush CreateBackground(BubbleSettings appearance)
  {
    var color = IsColor(appearance.BackgroundColor)
      ? (Color)ColorConverter.ConvertFromString(appearance.BackgroundColor)
      : (Color)ColorConverter.ConvertFromString(new BubbleSettings().BackgroundColor);
    var background = new SolidColorBrush(color);
    if (string.IsNullOrEmpty(appearance.BackgroundImageBase64))
      return background;

    try
    {
      var image = LoadImage(appearance.BackgroundImageBase64);
      var rect = new Rect(0, 0, image.PixelWidth, image.PixelHeight);
      var drawing = new DrawingGroup();
      using (var context = drawing.Open())
      {
        context.DrawRectangle(background, null, rect);
        context.PushOpacity(InRange(appearance.BackgroundImageOpacity, 0, 1) ? appearance.BackgroundImageOpacity : 1);
        context.DrawImage(image, rect);
        context.Pop();
      }
      var brush = new DrawingBrush(drawing) { Stretch = Stretch.UniformToFill };
      brush.Freeze();
      return brush;
    }
    catch (Exception)
    {
      // A damaged saved image must not prevent translation or clipboard use.
      return background;
    }
  }

  private static BitmapSource LoadImage(string data)
  {
    lock (ImageCacheLock)
    {
      if (_cachedImageData == data && _cachedImage is not null)
        return _cachedImage;
      if (data.Length > ((MaxImageBytes + 2) / 3) * 4)
        throw Invalid("Skin_ErrorImageSize", "Images must be at most 4 MB and 4096 × 4096 pixels.");
      try
      {
        var bytes = Convert.FromBase64String(data);
        if (bytes.Length > MaxImageBytes)
          throw Invalid("Skin_ErrorImageSize", "Images must be at most 4 MB and 4096 × 4096 pixels.");
        using var stream = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var image = decoder.Frames[0];
        if (image.PixelWidth > MaxImageDimension || image.PixelHeight > MaxImageDimension)
          throw Invalid("Skin_ErrorImageSize", "Images must be at most 4 MB and 4096 × 4096 pixels.");
        image.Freeze();
        _cachedImageData = data;
        _cachedImage = image;
        return image;
      }
      catch (InvalidDataException) { throw; }
      catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException or IOException)
      {
        throw Invalid("Skin_ErrorImage", "The background image could not be read. Choose PNG, JPG or BMP.");
      }
    }
  }

  private static async Task<byte[]> ReadFileAsync(string path, int maxBytes, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    if (stream.Length > maxBytes)
      throw maxBytes == MaxImageBytes
        ? Invalid("Skin_ErrorImageSize", "Images must be at most 4 MB and 4096 × 4096 pixels.")
        : Invalid("Skin_ErrorFileSize", "Skin files must be no larger than 6 MB.");
    var bytes = new byte[(int)stream.Length];
    await stream.ReadExactlyAsync(bytes, ct);
    return bytes;
  }

  private static bool IsColor(string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
      return false;
    try { return ColorConverter.ConvertFromString(value) is Color; }
    catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException) { return false; }
  }

  private static bool InRange(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;

  private static InvalidDataException Invalid(string key, string fallback)
  {
    var error = new InvalidDataException(LocalizationService.GetString(key, fallback));
    error.Data["LocalizationKey"] = key;
    return error;
  }
}
