using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using RapidOcrNet;
using SkiaSharp;

namespace ScreenTranslator.Services;

public sealed class RapidOcrEngineService : IDisposable, IRapidOcrEngine
{
  public static RapidOcrEngineService Shared { get; } = new(RapidOcrModelManager.Default);

  private readonly RapidOcrModelManager _modelManager;
  private readonly object _syncRoot = new();
  private RapidOcr? _engine;

  public RapidOcrEngineService(RapidOcrModelManager modelManager)
  {
    _modelManager = modelManager;
  }

  public bool IsReady => _modelManager.IsReady;

  public string? TryRecognize(Bitmap bitmap, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    if (!_modelManager.IsReady)
      return null;

    using var skBitmap = ConvertToSkBitmap(bitmap);
    ct.ThrowIfCancellationRequested();

    lock (_syncRoot)
    {
      ct.ThrowIfCancellationRequested();
      if (!_modelManager.IsReady)
        return null;

      var engine = EnsureEngineLocked();
      var options = new RapidOcrOptions
      {
        Padding = 24,
        MaxSideLen = 1536,
        BoxScoreThresh = 0.45f,
        BoxThresh = 0.3f,
        UnClipRatio = 1.6f,
        DoAngle = false,
        MostAngle = false,
      };

      var result = engine.Detect(skBitmap, options);
      ct.ThrowIfCancellationRequested();
      return ExtractOrderedText(result);
    }
  }

  public void ResetEngine()
  {
    lock (_syncRoot)
    {
      _engine?.Dispose();
      _engine = null;
    }
  }

  public void Dispose()
  {
    ResetEngine();
  }

  private RapidOcr EnsureEngineLocked()
  {
    if (_engine is not null)
      return _engine;

    var engine = new RapidOcr();
    var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    try
    {
      engine.InitModels(
        _modelManager.DetModelPath,
        _modelManager.ClsModelPath,
        _modelManager.RecModelPath,
        _modelManager.DictPath,
        numThread: threads);
      _engine = engine;
      return engine;
    }
    catch
    {
      engine.Dispose();
      throw;
    }
  }

  private static SKBitmap ConvertToSkBitmap(Bitmap src)
  {
    using var bgra = EnsureFormat32bppArgb(src);
    var width = bgra.Width;
    var height = bgra.Height;
    var skBitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));

    var rect = new Rectangle(0, 0, width, height);
    var srcData = bgra.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    try
    {
      var rowBytes = width * 4;
      var dstStride = skBitmap.RowBytes;
      var dstPtr = skBitmap.GetPixels();
      var rowBuffer = new byte[rowBytes];

      for (var y = 0; y < height; y++)
      {
        var srcRow = IntPtr.Add(srcData.Scan0, y * srcData.Stride);
        var dstRow = IntPtr.Add(dstPtr, y * dstStride);
        Marshal.Copy(srcRow, rowBuffer, 0, rowBytes);
        Marshal.Copy(rowBuffer, 0, dstRow, rowBytes);
      }
    }
    finally
    {
      bgra.UnlockBits(srcData);
    }

    return skBitmap;
  }

  private static Bitmap EnsureFormat32bppArgb(Bitmap src)
  {
    if (src.PixelFormat == PixelFormat.Format32bppArgb)
      return (Bitmap)src.Clone();

    var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.DrawImage(src, 0, 0, src.Width, src.Height);
    return bmp;
  }

  private static string ExtractOrderedText(OcrResult result)
  {
    if (result.TextBlocks is not { Length: > 0 })
      return (result.StrRes ?? string.Empty).Trim();

    var sb = new StringBuilder();
    foreach (var block in result.TextBlocks)
    {
      var text = block.Chars is { Length: > 0 }
        ? string.Concat(block.Chars).Trim()
        : string.Empty;
      if (string.IsNullOrWhiteSpace(text))
        continue;

      if (sb.Length > 0)
        sb.AppendLine();

      sb.Append(text);
    }

    return sb.Length > 0 ? sb.ToString() : (result.StrRes ?? string.Empty).Trim();
  }
}
