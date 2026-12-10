using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using SkiaSharp;

namespace ScreenTranslator.Services;

internal interface IRapidOcrSession : IDisposable
{
  OcrResult Detect(SKBitmap bitmap, RapidOcrOptions options);
}

public sealed class RapidOcrEngineService : IDisposable, IRapidOcrEngine
{
  internal static readonly TimeSpan DefaultIdleUnloadDelay = TimeSpan.FromSeconds(45);

  public static RapidOcrEngineService Shared { get; } = new(RapidOcrModelManager.Default);

  private readonly RapidOcrModelManager _modelManager;
  private readonly TimeSpan _idleUnloadDelay;
  private readonly Func<IRapidOcrSession>? _sessionFactory;
  private readonly object _syncRoot = new();
  private IRapidOcrSession? _engine;
  private System.Threading.Timer? _idleUnloadTimer;
  private long _activityVersion;
  private bool _disposed;

  public RapidOcrEngineService(RapidOcrModelManager modelManager)
    : this(modelManager, DefaultIdleUnloadDelay, sessionFactory: null)
  {
  }

  internal RapidOcrEngineService(
    RapidOcrModelManager modelManager,
    TimeSpan idleUnloadDelay,
    Func<IRapidOcrSession>? sessionFactory = null)
  {
    _modelManager = modelManager;
    _idleUnloadDelay = idleUnloadDelay;
    _sessionFactory = sessionFactory;
  }

  public bool IsReady => _sessionFactory is not null || _modelManager.IsReady;

  internal bool IsEngineLoaded
  {
    get
    {
      lock (_syncRoot)
      {
        return _engine is not null;
      }
    }
  }

  internal static SessionOptions CreateLowMemorySessionOptions(int numThreads)
  {
    var options = RapidOcr.GetDefaultSessionOptions(Math.Max(1, numThreads));
    // Prevent ONNX Runtime from caching ever-growing power-of-two CPU arenas across variable-size screenshots.
    options.EnableCpuMemArena = false;
    options.EnableMemoryPattern = false;
    return options;
  }

  public string? TryRecognize(Bitmap bitmap, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    if (!IsReady)
      return null;

    using var skBitmap = ConvertToSkBitmap(bitmap);
    ct.ThrowIfCancellationRequested();

    lock (_syncRoot)
    {
      ct.ThrowIfCancellationRequested();
      if (_disposed || !IsReady)
        return null;

      CancelIdleUnloadLocked();
      _activityVersion++;

      try
      {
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
      finally
      {
        ScheduleIdleUnloadLocked();
      }
    }
  }

  public void ResetEngine()
  {
    var unloaded = false;
    lock (_syncRoot)
    {
      CancelIdleUnloadLocked();
      if (_engine is not null)
      {
        _engine.Dispose();
        _engine = null;
        unloaded = true;
      }
    }

    if (unloaded)
    {
      MemoryReclaimService.ScheduleReclaim(150);
    }
  }

  public void Dispose()
  {
    lock (_syncRoot)
    {
      if (_disposed)
        return;

      _disposed = true;
      _idleUnloadTimer?.Dispose();
      _idleUnloadTimer = null;
      _engine?.Dispose();
      _engine = null;
    }
  }

  private IRapidOcrSession EnsureEngineLocked()
  {
    if (_engine is not null)
      return _engine;

    if (_sessionFactory is not null)
    {
      _engine = _sessionFactory();
      return _engine;
    }

    var engine = new RapidOcr();
    var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    try
    {
      using var sessionOptions = CreateLowMemorySessionOptions(threads);
      engine.InitModels(
        _modelManager.DetModelPath,
        _modelManager.ClsModelPath,
        _modelManager.RecModelPath,
        _modelManager.DictPath,
        sessionOptions);
      _engine = new RapidOcrSessionAdapter(engine);
      return _engine;
    }
    catch
    {
      engine.Dispose();
      throw;
    }
  }

  private void CancelIdleUnloadLocked()
  {
    _idleUnloadTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
  }

  private void ScheduleIdleUnloadLocked()
  {
    if (_disposed || _engine is null || _idleUnloadDelay <= TimeSpan.Zero || _idleUnloadDelay == Timeout.InfiniteTimeSpan)
      return;

    var version = _activityVersion;
    _idleUnloadTimer ??= new System.Threading.Timer(OnIdleUnloadTimerFired, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    _idleUnloadTimer.Change(_idleUnloadDelay, Timeout.InfiniteTimeSpan);
    Volatile.Write(ref _scheduledUnloadVersion, version);
  }

  private long _scheduledUnloadVersion;

  private void OnIdleUnloadTimerFired(object? state)
  {
    if (!Monitor.TryEnter(_syncRoot))
      return;

    var unloaded = false;
    try
    {
      if (_disposed || _engine is null)
        return;

      if (_activityVersion != Volatile.Read(ref _scheduledUnloadVersion))
        return;

      _engine.Dispose();
      _engine = null;
      CancelIdleUnloadLocked();
      unloaded = true;
    }
    finally
    {
      Monitor.Exit(_syncRoot);
    }

    if (unloaded)
    {
      MemoryReclaimService.ScheduleReclaim(150);
    }
  }

  private static SKBitmap ConvertToSkBitmap(Bitmap src)
  {
    Bitmap? ownedConverted = null;
    var bgra = src;
    if (src.PixelFormat != PixelFormat.Format32bppArgb)
    {
      ownedConverted = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
      using var g = Graphics.FromImage(ownedConverted);
      g.DrawImage(src, 0, 0, src.Width, src.Height);
      bgra = ownedConverted;
    }

    try
    {
      var width = bgra.Width;
      var height = bgra.Height;
      var skBitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));

      var rect = new Rectangle(0, 0, width, height);
      var srcData = bgra.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
      var rowBytes = width * 4;
      var rowBuffer = ArrayPool<byte>.Shared.Rent(rowBytes);
      try
      {
        var dstStride = skBitmap.RowBytes;
        var dstPtr = skBitmap.GetPixels();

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
        ArrayPool<byte>.Shared.Return(rowBuffer);
        bgra.UnlockBits(srcData);
      }

      return skBitmap;
    }
    finally
    {
      ownedConverted?.Dispose();
    }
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

  private sealed class RapidOcrSessionAdapter(RapidOcr inner) : IRapidOcrSession
  {
    public OcrResult Detect(SKBitmap bitmap, RapidOcrOptions options) => inner.Detect(bitmap, options);
    public void Dispose() => inner.Dispose();
  }
}
