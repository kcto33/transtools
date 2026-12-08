using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;

namespace ScreenTranslator.Tests;

public sealed class FeatureEnhancementsTests
{
  [Fact]
  public async Task OcrService_FallsBackToInstalledEngine_WhenRequestedLanguagePackIsMissing()
  {
    using var bitmap = RenderTextBitmap("HELLO 2026", 320, 80, 28);
    var ocr = new OcrService();

    // Even if 'fr-FR' or 'en' OCR pack is not installed on Windows, it should fall back cleanly instead of throwing.
    var result = await ocr.RecognizeAsync(bitmap, "fr-FR", CancellationToken.None);

    Assert.False(string.IsNullOrWhiteSpace(result));
    Assert.Contains("2026", result);
  }

  [Fact]
  public async Task ScreenshotOverlayWindow_ExtractTextFromImageAsync_ExtractsTextFromBitmapSource()
  {
    using var drawingBmp = RenderTextBitmap("SCREEN OCR 42", 380, 90, 28);
    var bitmapSource = ConvertDrawingBitmapToBitmapSource(drawingBmp);

    var extracted = await ScreenshotOverlayWindow.ExtractTextFromImageAsync(bitmapSource, CancellationToken.None);

    Assert.False(string.IsNullOrWhiteSpace(extracted));
    Assert.Contains("42", extracted);
  }

  [Fact]
  public async Task LookupQueryService_ConvertAnswerCurrencyAsync_SwitchesTargetLocallyWithoutCallingLlm()
  {
    var postCalls = 0;
    var rateCalls = 0;
    using var http = new HttpClient(new StubHandler((request, _) =>
    {
      if (request.Method == HttpMethod.Post)
      {
        postCalls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
      }

      rateCalls++;
      if (request.RequestUri!.AbsolutePath.EndsWith("/BOB/USD", StringComparison.Ordinal))
      {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
          Content = new StringContent("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}""", Encoding.UTF8, "application/json"),
        });
      }

      if (request.RequestUri!.AbsolutePath.EndsWith("/BOB/CNY", StringComparison.Ordinal))
      {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
          Content = new StringContent("""{"date":"2026-12-01","base":"BOB","quote":"CNY","rate":0.6087}""", Encoding.UTF8, "application/json"),
        });
      }

      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }));

    var service = new LookupQueryService(http);
    var initial = await service.QueryAsync(
      new LookupSettings(),
      [new LookupInput("BOB 130")],
      [],
      null,
      "USD",
      chinese: true,
      _ => { },
      CancellationToken.None);

    Assert.Equal("130 玻利维亚诺 ≈ 10.92 美元", initial.Summary);
    Assert.NotNull(initial.Currency);
    Assert.Equal("USD", initial.Currency!.TargetCurrency);
    Assert.Equal(0, postCalls);

    var switched = await service.ConvertAnswerCurrencyAsync(initial, "CNY", chinese: true, CancellationToken.None);

    Assert.Equal("130 玻利维亚诺 ≈ 79.13 人民币", switched.Summary);
    Assert.Equal("CNY", switched.Currency!.TargetCurrency);
    Assert.Contains("1 BOB = 0.6087 CNY (2026-12-01)", switched.Details);
    Assert.Equal(0, postCalls);
    Assert.Equal(2, rateCalls);
  }

  [Fact]
  public Task LookupBubbleWindow_ShowsCurrencySwitcherAndRaisesSelectionEvent() => RunOnStaAsync(() =>
  {
    var bubble = new LookupBubbleWindow(new LookupSettings(), new BubbleSettings());
    try
    {
      var currencyCtx = new LookupCurrencyContext(
        new CurrencyAmount("BOB", 130m),
        "USD",
        "130 玻利维亚诺",
        "BOB 是玻利维亚的货币，称为玻利维亚诺。",
        null);
      bubble.SetAnswer(new LookupAnswer(
        "130 玻利维亚诺 ≈ 10.92 美元",
        "130 玻利维亚诺 ≈ 10.92 美元\n1 BOB = 0.083963 USD (2026-12-01)",
        null,
        CurrencyConverted: true,
        Currency: currencyCtx));

      var panel = (FrameworkElement)bubble.FindName("CurrencySwitchPanel")!;
      Assert.Equal(Visibility.Visible, panel.Visibility);

      string? requested = null;
      bubble.CurrencySwitchRequested += code => requested = code;

      var list = (ItemsControl)bubble.FindName("CurrencySwitchList")!;
      Assert.Equal(4, list.Items.Count);

      // Trigger click handler directly via the window's method path by creating a matching button.
      var btn = new WpfButton { Tag = "CNY" };
      typeof(LookupBubbleWindow)
        .GetMethod("CurrencyChip_Click", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .Invoke(bubble, [btn, new RoutedEventArgs()]);

      Assert.Equal("CNY", requested);
    }
    finally
    {
      bubble.Close();
    }

    return Task.CompletedTask;
  });

  [Fact]
  public void ClipboardHistoryService_StoresAndDeduplicatesMixedTextAndImageEntries()
  {
    using var service = new ClipboardHistoryService(maxItems: 3, enableListener: false);
    var pngA = CreateSamplePngBytes(Colors.CornflowerBlue, 32, 20);
    var pngB = CreateSamplePngBytes(Colors.OrangeRed, 48, 24);

    service.AddTextEntry("first text");
    service.AddImageEntry(pngA, 32, 20);
    service.AddImageEntry(pngB, 48, 24);

    var entries = service.GetRecentEntries();
    Assert.Equal(3, entries.Count);
    Assert.Equal(ClipboardHistoryEntryKind.Image, entries[0].Kind);
    Assert.Equal(48, entries[0].ImageWidth);
    Assert.Equal(ClipboardHistoryEntryKind.Image, entries[1].Kind);
    Assert.Equal(32, entries[1].ImageWidth);
    Assert.Equal(ClipboardHistoryEntryKind.Text, entries[2].Kind);
    Assert.Equal("first text", entries[2].Text);

    // Re-adding pngA moves it to index 0 without creating a duplicate.
    service.AddImageEntry(pngA, 32, 20);
    entries = service.GetRecentEntries();
    Assert.Equal(3, entries.Count);
    Assert.Equal(32, entries[0].ImageWidth);
    Assert.Equal(48, entries[1].ImageWidth);

    // Backward-compatible GetRecent() still returns only text items.
    Assert.Equal(["first text"], service.GetRecent());

    // Shrinking maxItems trims oldest entries cleanly.
    service.UpdateMaxItems(2);
    Assert.Equal(2, service.GetRecentEntries().Count);
  }

  [Fact]
  public Task PasteHistoryWindow_DisplaysMixedTextAndImageEntries() => RunOnStaAsync(() =>
  {
    var window = new PasteHistoryWindow(new BubbleSettings());
    try
    {
      var png = CreateSamplePngBytes(Colors.SeaGreen, 64, 32);
      var entries = new[]
      {
        ClipboardHistoryEntry.FromImage(png, ClipboardHistoryService.ComputeImageHash(png), 64, 32),
        ClipboardHistoryEntry.FromText("hello clipboard"),
      };

      window.SetEntries(entries);
      Assert.Equal(0, window.SelectedIndex);
      Assert.Equal(ClipboardHistoryEntryKind.Image, window.SelectedEntry!.Kind);

      window.MoveSelection(1);
      Assert.Equal(1, window.SelectedIndex);
      Assert.Equal(ClipboardHistoryEntryKind.Text, window.SelectedEntry!.Kind);
      Assert.Equal("hello clipboard", window.SelectedText);
    }
    finally
    {
      window.Close();
    }

    return Task.CompletedTask;
  });

  private static Bitmap RenderTextBitmap(string text, int width, int height, float fontSizePx)
  {
    var bitmap = new Bitmap(width, height);
    using var g = Graphics.FromImage(bitmap);
    using var font = new Font("Consolas", fontSizePx, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel);
    g.Clear(System.Drawing.Color.White);
    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    g.DrawString(text, font, System.Drawing.Brushes.Black, 16, 20);
    return bitmap;
  }

  private static BitmapSource ConvertDrawingBitmapToBitmapSource(Bitmap bmp)
  {
    var data = bmp.LockBits(
      new Rectangle(0, 0, bmp.Width, bmp.Height),
      System.Drawing.Imaging.ImageLockMode.ReadOnly,
      System.Drawing.Imaging.PixelFormat.Format32bppArgb);
    try
    {
      var source = BitmapSource.Create(
        bmp.Width, bmp.Height, 96, 96, PixelFormats.Bgra32, null,
        data.Scan0, data.Stride * bmp.Height, data.Stride);
      source.Freeze();
      return source;
    }
    finally
    {
      bmp.UnlockBits(data);
    }
  }

  private static byte[] CreateSamplePngBytes(WpfColor color, int width, int height)
  {
    var wb = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
    var pixels = new byte[width * height * 4];
    for (var i = 0; i < pixels.Length; i += 4)
    {
      pixels[i] = color.B;
      pixels[i + 1] = color.G;
      pixels[i + 2] = color.R;
      pixels[i + 3] = color.A;
    }
    wb.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(wb));
    using var ms = new MemoryStream();
    encoder.Save(ms);
    return ms.ToArray();
  }

  private static Task RunOnStaAsync(Func<Task> test)
  {
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      var dispatcher = Dispatcher.CurrentDispatcher;
      SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
      _ = RunAsync();
      Dispatcher.Run();

      async Task RunAsync()
      {
        try
        {
          await test();
          completion.TrySetResult();
        }
        catch (Exception ex)
        {
          completion.TrySetException(ex);
        }
        finally
        {
          dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        }
      }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
  }

  private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
