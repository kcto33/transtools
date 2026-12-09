using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class OcrServiceTests
{
  [Fact]
  public async Task RecognizeAsync_RunsLocalInferenceOffTheUiThread()
  {
    using var bitmap = new Bitmap(80, 40);
    using var releaseInference = new ManualResetEventSlim();
    var engine = new BlockingRapidOcrEngine(releaseInference);
    Task<string>? recognition = null;
    var uiThreadId = 0;
    try
    {
      WpfTestThread.Run(() =>
      {
        uiThreadId = Environment.CurrentManagedThreadId;
        recognition = new OcrService(engine).RecognizeAsync(bitmap, "zh-Hans", CancellationToken.None);
      });
      await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
      Assert.NotEqual(uiThreadId, engine.ThreadId);
      Assert.False(recognition!.IsCompleted);
    }
    finally
    {
      releaseInference.Set();
    }
    Assert.Equal("离线识别", await recognition!.WaitAsync(TimeSpan.FromSeconds(2)));
  }

  [Fact]
  public async Task VisionOcr_RequestCancellationWithoutCallerCancellation_IsReportedAsTimeout()
  {
    using var http = new HttpClient(new CanceledVisionHandler());
    var settings = new LookupSettings { KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N")) };
    var client = new QwenLookupClient(http);
    await Assert.ThrowsAsync<TimeoutException>(() => client.ExtractTextAsync(settings, [1], "image/png", null, CancellationToken.None));
  }

  [Fact]
  public async Task VisionOcr_CallerCancellation_RemainsCancellation()
  {
    using var cts = new CancellationTokenSource();
    using var http = new HttpClient(new CanceledVisionHandler(cts.Cancel));
    var settings = new LookupSettings { KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N")) };
    var client = new QwenLookupClient(http);
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ExtractTextAsync(settings, [1], "image/png", null, cts.Token));
  }

  private sealed class BlockingRapidOcrEngine(ManualResetEventSlim release) : IRapidOcrEngine
  {
    public bool IsReady => true;
    public int ThreadId { get; private set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? TryRecognize(Bitmap bitmap, CancellationToken ct)
    {
      ThreadId = Environment.CurrentManagedThreadId;
      Started.TrySetResult();
      release.Wait(ct);
      return "离线识别";
    }
  }

  private sealed class CanceledVisionHandler(Action? cancelCaller = null) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      cancelCaller?.Invoke();
      return Task.FromCanceled<HttpResponseMessage>(new CancellationToken(canceled: true));
    }
  }

  [Fact]
  public async Task RecognizeAsync_ReturnsText_ForTightSmallWordImage()
  {
    using var bitmap = CreateWordBitmap(width: 90, height: 30, fontSizePx: 12, x: 8, y: 5, text: "youdao");
    var service = new OcrService();

    var result = await service.RecognizeAsync(bitmap, "auto", CancellationToken.None);

    Assert.False(string.IsNullOrWhiteSpace(result));
  }

  [Fact]
  public async Task RecognizeAsync_PreservesLineBreaks_ForMultilineImage()
  {
    using var bitmap = CreateMultilineBitmap();
    var service = new OcrService();

    var result = await service.RecognizeAsync(bitmap, "en", CancellationToken.None);

    Assert.Contains(Environment.NewLine, result);
  }

  [Fact]
  public void NormalizeOcrText_RemovesSpuriousCjkSpaces_WhilePreservingEnglishSpaces()
  {
    var input = "体 验 ：\n拖 动 、 可 划 选 /\nPreview is not available\nDownload tra";

    var normalized = OcrService.NormalizeOcrText(input);

    Assert.Equal("体验：\n拖动、可划选/\nPreview is not available\nDownload tra", normalized);
  }

  [Fact]
  public void CreatePreparedBitmap_UpscalesAndPadsMediumDesktopCapture()
  {
    using var bitmap = new Bitmap(579, 309);
    using var prepared = OcrService.CreatePreparedBitmap(bitmap);

    Assert.True(prepared.Width > bitmap.Width * 2);
    Assert.True(prepared.Height > bitmap.Height * 2);
    Assert.True(prepared.Width <= 3200);
    Assert.True(prepared.Height <= 3200);
  }

  [Fact]
  public void CleanVisionOcrOutput_StripsHiddenThinkAndMarkdownFences()
  {
    var raw = "<think>internal</think>\n```text\n第一行\nSecond line\n```";

    var cleaned = QwenLookupClient.CleanVisionOcrOutput(raw);

    Assert.Equal("第一行\nSecond line", cleaned);
  }

  [Fact]
  public void ShouldUseRapidOcr_MatchesSupportedLanguages()
  {
    Assert.True(OcrService.ShouldUseRapidOcr("auto"));
    Assert.True(OcrService.ShouldUseRapidOcr("zh-Hans"));
    Assert.True(OcrService.ShouldUseRapidOcr("zh-Hant"));
    Assert.True(OcrService.ShouldUseRapidOcr("en"));
    Assert.True(OcrService.ShouldUseRapidOcr("ja-JP"));
    Assert.False(OcrService.ShouldUseRapidOcr("ar-SA"));
  }

  [Fact]
  public async Task RapidOcrModelManager_DownloadsAtomically_ReportsReady_AndDeletesCleanly()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), "transtools-ocr-test-" + Guid.NewGuid().ToString("N"));
    try
    {
      using var http = new HttpClient(new StubModelHttpHandler());
      var manager = new RapidOcrModelManager(tempDir, http);

      Assert.False(manager.IsReady);
      Assert.Equal(0, manager.GetInstalledSizeBytes());

      using var engine = new RapidOcrEngineService(manager);
      using var dummyBmp = new Bitmap(32, 32);
      Assert.Null(engine.TryRecognize(dummyBmp));

      var reported = new List<RapidOcrDownloadProgress>();
      await manager.EnsureDownloadedAsync(new InlineProgress<RapidOcrDownloadProgress>(reported.Add), CancellationToken.None);

      Assert.True(manager.IsReady);
      Assert.True(manager.GetInstalledSizeBytes() > 5_000_000);
      Assert.NotEmpty(reported);
      Assert.Equal(1.0, reported[^1].ProgressFraction, precision: 3);

      manager.DeleteModels();
      Assert.False(manager.IsReady);
      Assert.Equal(0, manager.GetInstalledSizeBytes());
    }
    finally
    {
      if (Directory.Exists(tempDir))
        Directory.Delete(tempDir, recursive: true);
    }
  }

  private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
  {
    public void Report(T value) => onReport(value);
  }

  private sealed class StubModelHttpHandler : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
      var size = url.Contains("det", StringComparison.OrdinalIgnoreCase) ? 1_050_000
        : url.Contains("cls", StringComparison.OrdinalIgnoreCase) ? 250_000
        : url.Contains("rec", StringComparison.OrdinalIgnoreCase) ? 4_050_000
        : 20_000;

      var response = new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new ByteArrayContent(new byte[size]),
      };
      return Task.FromResult(response);
    }
  }

  private static Bitmap CreateWordBitmap(int width, int height, float fontSizePx, int x, int y, string text)
  {
    var bitmap = new Bitmap(width, height);
    using var graphics = Graphics.FromImage(bitmap);
    using var font = new Font("Segoe UI", fontSizePx, FontStyle.Regular, GraphicsUnit.Pixel);

    graphics.Clear(Color.White);
    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    graphics.DrawString(text, font, Brushes.Black, x, y);

    return bitmap;
  }

  private static Bitmap CreateMultilineBitmap()
  {
    var bitmap = new Bitmap(800, 220);
    using var graphics = Graphics.FromImage(bitmap);
    using var font = new Font("Consolas", 30, FontStyle.Regular, GraphicsUnit.Pixel);

    graphics.Clear(Color.White);
    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    graphics.DrawString("first line", font, Brushes.Black, 20, 20);
    graphics.DrawString("second line", font, Brushes.Black, 20, 85);
    graphics.DrawString("third line", font, Brushes.Black, 20, 150);

    return bitmap;
  }
}
