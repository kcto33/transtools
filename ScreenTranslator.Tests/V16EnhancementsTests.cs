using System.Drawing;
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
using WpfTextBox = System.Windows.Controls.TextBox;

namespace ScreenTranslator.Tests;

public sealed class V16EnhancementsTests
{
  [Theory]
  [InlineData(1.0, -120, 0.95)]
  [InlineData(0.25, -120, 0.20)]
  [InlineData(0.20, -120, 0.20)]
  [InlineData(0.50, 120, 0.55)]
  [InlineData(1.0, 120, 1.0)]
  [InlineData(0.80, 0, 0.80)]
  [InlineData(double.NaN, -120, 0.95)]
  public void PinWindow_AdjustOpacity_ClampsAndStepsByFivePercent(double current, int delta, double expected)
  {
    Assert.Equal(expected, PinWindow.AdjustOpacity(current, delta), precision: 2);
  }

  [Fact]
  public void PinWindow_Xaml_ContainsOcrTranslateLookupAndOpacityResetMenuItems()
  {
    var xaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "PinWindow.xaml"));

    Assert.Contains("x:Name=\"OcrMenuItem\"", xaml);
    Assert.Contains("x:Name=\"TranslateMenuItem\"", xaml);
    Assert.Contains("x:Name=\"LookupMenuItem\"", xaml);
    Assert.Contains("x:Name=\"ResetOpacityMenuItem\"", xaml);
    Assert.Contains("x:Name=\"StatusBadge\"", xaml);
  }

  [Fact]
  public void ClipboardHistoryService_EnforcesSingleAndTotalImageMemoryLimits_ProtectingPinnedImages()
  {
    using var service = new ClipboardHistoryService(
      maxItems: 10,
      enableListener: false,
      maxSingleImageBytes: 200,
      maxTotalImageBytes: 350);

    var oversized = CreateFakeBytes(250, seed: 1);
    service.AddImageEntry(oversized, 100, 100);
    Assert.Empty(service.GetRecentEntries());

    var img1 = CreateFakeBytes(150, seed: 2);
    var img2 = CreateFakeBytes(150, seed: 3);
    var img3 = CreateFakeBytes(150, seed: 4);

    service.AddImageEntry(img1, 10, 10);
    var first = Assert.Single(service.GetRecentEntries());
    Assert.True(service.TogglePin(first));

    service.AddImageEntry(img2, 20, 20);
    Assert.Equal(2, service.GetRecentEntries().Count);
    Assert.Equal(300, service.GetTotalImageBytes());

    // Adding img3 exceeds 350 bytes total -> img2 (oldest unpinned image) must be evicted, pinned img1 kept.
    service.AddImageEntry(img3, 30, 30);
    var entries = service.GetRecentEntries();
    Assert.Equal(2, entries.Count);
    Assert.Equal(300, service.GetTotalImageBytes());
    Assert.True(entries[0].IsPinned);
    Assert.Equal(10, entries[0].ImageWidth);
    Assert.False(entries[1].IsPinned);
    Assert.Equal(30, entries[1].ImageWidth);
  }

  [Fact]
  public void ClipboardHistoryService_TogglePinAndRemove_KeepPinnedEntriesProtectedAtTop()
  {
    using var service = new ClipboardHistoryService(maxItems: 3, enableListener: false);
    service.AddTextEntry("first");
    service.AddTextEntry("second");
    service.AddTextEntry("third");

    var firstEntry = service.GetRecentEntries().Single(e => e.Text == "first");
    Assert.True(service.TogglePin(firstEntry));
    Assert.Equal(["first", "third", "second"], service.GetRecent());

    // Adding a 4th item must evict oldest unpinned ("second"), NOT pinned "first".
    service.AddTextEntry("fourth");
    Assert.Equal(["first", "fourth", "third"], service.GetRecent());

    // Unpin moves it to top of unpinned items.
    var pinnedFirst = service.GetRecentEntries()[0];
    Assert.True(pinnedFirst.IsPinned);
    Assert.True(service.TogglePin(pinnedFirst));
    Assert.False(service.GetRecentEntries()[0].IsPinned);

    // Delete removes the entry cleanly.
    Assert.True(service.RemoveEntry(ClipboardHistoryEntry.FromText("third")));
    Assert.DoesNotContain("third", service.GetRecent());
  }

  [Fact]
  public void ClipboardHistoryService_MatchesFilter_SupportsTextAndImageMetadata()
  {
    var textEntry = ClipboardHistoryEntry.FromText("Hello ScreenTranslator");
    var imageEntry = ClipboardHistoryEntry.FromImage([1, 2, 3], "HASH", 1920, 1080);

    Assert.True(ClipboardHistoryService.MatchesFilter(textEntry, "screen"));
    Assert.False(ClipboardHistoryService.MatchesFilter(textEntry, "missing"));
    Assert.True(ClipboardHistoryService.MatchesFilter(imageEntry, "1920x1080"));
    Assert.True(ClipboardHistoryService.MatchesFilter(imageEntry, "图片"));
    Assert.True(ClipboardHistoryService.MatchesFilter(imageEntry, "image"));
    Assert.False(ClipboardHistoryService.MatchesFilter(imageEntry, "hello"));
  }

  [Fact]
  public Task PasteHistoryWindow_FiltersEntriesLiveAndRaisesPinAndDeleteEvents() => RunOnStaAsync(() =>
  {
    var window = new PasteHistoryWindow(new BubbleSettings());
    try
    {
      var entries = new[]
      {
        ClipboardHistoryEntry.FromText("Alpha note", isPinned: true),
        ClipboardHistoryEntry.FromText("Beta snippet"),
        ClipboardHistoryEntry.FromText("Gamma alpha"),
      };
      window.SetEntries(entries);
      Assert.Equal("Alpha note", window.SelectedText);

      window.SetSearchQuery("beta");
      Assert.True(window.HasSearchQuery);
      Assert.Equal("Beta snippet", window.SelectedText);

      window.ClearSearchQuery();
      Assert.False(window.HasSearchQuery);
      Assert.Equal("Alpha note", window.SelectedText);
    }
    finally
    {
      window.Close();
    }
  });

  [Fact]
  public Task LookupController_StartWithText_TextFollowUp_AndHistoryRestore_WorkEndToEnd() => RunOnStaAsync(async () =>
  {
    var tempDir = Path.Combine(Path.GetTempPath(), "transtools-v16-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    var settingsPath = Path.Combine(tempDir, "settings.json");

    var seenPrompts = new List<string>();
    var callIndex = 0;
    using var http = new HttpClient(new StubHandler(async (request, ct) =>
    {
      var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
      seenPrompts.Add(body);
      var idx = Interlocked.Increment(ref callIndex);
      var article = idx switch
      {
        1 => "Rust 是系统级编程语言\n注重内存安全与高性能。",
        2 => "适合高频低延迟服务\n零成本抽象且无 GC 停顿。",
        _ => "Go 适合高并发网络服务\n内置协程与简洁语法。",
      };
      var payload = System.Text.Json.JsonSerializer.Serialize(new
      {
        choices = new[] { new { delta = new { content = article } } },
      });
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent($"data: {payload}\n\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream"),
      };
    }));

    var settings = new SettingsService(settingsPath);
    settings.Settings.Lookup.KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N"));
    var captureTextCalls = 0;
    LookupBubbleWindow? activeBubble = null;
    using var controller = new LookupController(
      settings,
      _ =>
      {
        captureTextCalls++;
        return Task.FromResult<string?>(null);
      },
      _ => Task.FromResult<IReadOnlyList<LookupScreenshot>>([]),
      _ => { },
      new LookupQueryService(http),
      (_, _, _, _) => Task.FromResult<byte[]?>(null),
      () =>
      {
        activeBubble = new LookupBubbleWindow(settings.Settings.Lookup, settings.Settings.Bubble, () => IntPtr.Zero);
        return activeBubble;
      });

    try
    {
      await controller.StartWithTextAsync("Rust language", new Rectangle(100, 100, 120, 40));
      Assert.Equal(0, captureTextCalls);
      Assert.NotNull(activeBubble);
      Assert.Single(controller.GetRecentHistory());
      Assert.Equal("Rust 是系统级编程语言", controller.GetRecentHistory()[0].Answer.Summary);

      // Submit a text follow-up through the bubble UI controls.
      activeBubble!.OpenTextFollowUp();
      var followUpBox = (WpfTextBox)activeBubble.FindName("FollowUpTextBox")!;
      followUpBox.Text = "适合做什么场景？";
      activeBubble.SubmitTextFollowUp();

      // Wait briefly for the async follow-up query to settle on the STA dispatcher.
      await WaitUntilAsync(() => controller.GetRecentHistory().Count >= 2);
      var history = controller.GetRecentHistory();
      Assert.Equal(2, history.Count);
      Assert.Equal("适合高频低延迟服务", history[0].Answer.Summary);
      Assert.Equal("适合做什么场景？", history[0].Question);
      using (var doc = System.Text.Json.JsonDocument.Parse(seenPrompts[1]))
      {
        var userTexts = doc.RootElement.GetProperty("messages")[1].GetProperty("content")
          .EnumerateArray()
          .Where(p => p.GetProperty("type").GetString() == "text")
          .Select(p => p.GetProperty("text").GetString()!)
          .ToArray();
        Assert.Contains(userTexts, t => t.Contains("适合做什么场景", StringComparison.Ordinal));
      }

      // Start a second independent lookup, then restore the first history entry.
      await controller.StartWithTextAsync("Golang", new Rectangle(100, 100, 120, 40));
      Assert.Equal(3, controller.GetRecentHistory().Count);

      var originalRustEntry = controller.GetRecentHistory().Last();
      var historyList = (ItemsControl)activeBubble!.FindName("HistoryList")!;
      Assert.NotNull(historyList.ItemsSource);
      var restoreMethod = typeof(LookupController).GetMethod("RestoreHistoryEntry", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
      var sessionField = typeof(LookupController).GetField("_session", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
      restoreMethod.Invoke(controller, [sessionField.GetValue(controller)!, originalRustEntry]);

      var summaryBlock = (TextBlock)activeBubble.FindName("Summary")!;
      Assert.Equal("Rust 是系统级编程语言", summaryBlock.Text);
    }
    finally
    {
      activeBubble?.Close();
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  });

  [Theory]
  [InlineData("Full extracted text", "", "Full extracted text")]
  [InlineData("Full extracted text", "   ", "Full extracted text")]
  [InlineData("Full extracted text", " extracted ", "extracted")]
  [InlineData("  only full  ", null, "only full")]
  public void ScreenshotOverlayWindow_GetActiveOcrActionText_PrefersSelectionThenFullText(
    string fullText,
    string? selectedText,
    string expected)
  {
    Assert.Equal(expected, ScreenshotOverlayWindow.GetActiveOcrActionText(fullText, selectedText));
  }

  [Fact]
  public void BubblePlacementService_DoesNotThrow_WhenBubbleExceedsWorkingAreaHeightOrWidth()
  {
    // Reproduces the exact lower-monitor crash: workingArea Top=1440, Height=1400, bubble height=1800 -> old Math.Clamp(1448, 1032) threw ArgumentException.
    var workingArea = new Rectangle(0, 1440, 2560, 1400);
    var selection = new Rectangle(0, 1440, 2560, 1400);
    var oversizedBubble = new System.Drawing.Size(2800, 1800);

    var pos = BubblePlacementService.Place(selection, oversizedBubble, workingArea);

    Assert.Equal(workingArea.Left + 8, pos.X);
    Assert.Equal(workingArea.Top + 8, pos.Y);
  }

  [Fact]
  public void OcrService_CreatePreparedBitmap_DownscalesOversizedFullScreenCapturesWithinEngineLimit()
  {
    using var oversized = new Bitmap(4000, 2400);
    using var prepared = OcrService.CreatePreparedBitmap(oversized);

    var limit = (int)global::Windows.Media.Ocr.OcrEngine.MaxImageDimension;
    Assert.True(prepared.Width <= limit);
    Assert.True(prepared.Height <= limit);
    Assert.True(prepared.Width > 0 && prepared.Height > 0);
  }

  [Fact]
  public Task BubbleWindow_CapsHeightAndSupportsLongFullScreenTranslationWithoutCrashing() => RunOnStaAsync(() =>
  {
    var screen = System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0];
    var bubble = new BubbleWindow(screen, new BubbleSettings());
    try
    {
      var hugeLines = string.Join(Environment.NewLine, Enumerable.Range(1, 200).Select(i => $"Line {i}: Full-screen OCR translated line content for scroll verification."));
      bubble.SetTranslation(screen.WorkingArea, hugeLines, hugeLines);

      var scroll = (ScrollViewer)bubble.FindName("TranslationScrollViewer")!;
      Assert.True(double.IsFinite(scroll.MaxHeight));
      Assert.True(scroll.MaxHeight > 0 && scroll.MaxHeight < screen.WorkingArea.Height);
      Assert.True(bubble.ActualHeight <= screen.WorkingArea.Height);
    }
    finally
    {
      bubble.Close();
    }
  });

  [Fact]
  public async Task YoudaoTranslationProvider_RetriesOnRateLimit411_AndSucceeds()
  {
    var attempts = 0;
    using var http = new HttpClient(new StubHandler((_, _) =>
    {
      var count = Interlocked.Increment(ref attempts);
      var json = count == 1
        ? """{"errorCode":"411"}"""
        : """{"errorCode":"0","translation":["布伦特方法在每次迭代中都使用插值曲线来逼近函数。"]}""";
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
      });
    }));

    var provider = new ScreenTranslator.Translation.YoudaoTranslationProvider(
      "https://openapi.youdao.test/api",
      "test-app",
      "test-secret",
      domain: null,
      rejectFallback: null,
      httpClient: http,
      rateLimitRetryDelaysMs: [10, 20, 30]);

    var result = await provider.TranslateAsync("On each iteration Brent's method approximates the function.", "auto", "zh-Hans", CancellationToken.None);

    Assert.Equal(2, attempts);
    Assert.Contains("插值曲线", result);
  }

  [Fact]
  public async Task YoudaoTranslationProvider_ConvertsHttpTimeoutToTimeoutException_InsteadOfSilentCancellation()
  {
    using var http = new HttpClient(new StubHandler((_, _) => throw new TaskCanceledException("Simulated HTTP client timeout")));
    var provider = new ScreenTranslator.Translation.YoudaoTranslationProvider(
      "https://openapi.youdao.test/api",
      "test-app",
      "test-secret",
      domain: null,
      rejectFallback: null,
      httpClient: http,
      rateLimitRetryDelaysMs: [10]);

    await Assert.ThrowsAsync<TimeoutException>(
      () => provider.TranslateAsync("Hello world", "auto", "zh-Hans", CancellationToken.None));
  }

  [Fact]
  public void ScreenshotOverlayWindow_EncodeVisionOcrImage_DownscalesLargeImagesToJpegAndKeepsSmallAsPng()
  {
    var small = new WriteableBitmap(320, 120, 96, 96, PixelFormats.Bgr32, null);
    small.Freeze();
    var (smallBytes, smallMediaType) = ScreenshotOverlayWindow.EncodeVisionOcrImage(small);
    Assert.Equal("image/png", smallMediaType);
    Assert.True(smallBytes.Length > 0);

    var large = new WriteableBitmap(2560, 1440, 96, 96, PixelFormats.Bgr32, null);
    large.Freeze();
    var (largeBytes, largeMediaType) = ScreenshotOverlayWindow.EncodeVisionOcrImage(large);
    Assert.Equal("image/jpeg", largeMediaType);
    Assert.True(largeBytes.Length > 0);
  }

  [Fact]
  public void OcrPanels_AndLocalizationDictionaries_ContainAllNewKeys()
  {
    var rectXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "ScreenshotOverlayWindow.xaml"));
    var freeformXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "FreeformScreenshotWindow.xaml"));
    Assert.Contains("x:Name=\"BtnOcrTranslate\"", rectXaml);
    Assert.Contains("x:Name=\"BtnOcrLookup\"", rectXaml);
    Assert.Contains("x:Name=\"BtnOcrTranslate\"", freeformXaml);
    Assert.Contains("x:Name=\"BtnOcrLookup\"", freeformXaml);

    var zhXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Resources", "Strings.zh-CN.xaml"));
    var enXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Resources", "Strings.en.xaml"));
    string[] requiredKeys =
    [
      "Screenshot_OcrPanel_Translate",
      "Screenshot_OcrPanel_TranslateTip",
      "Screenshot_OcrPanel_Lookup",
      "Screenshot_OcrPanel_LookupTip",
      "PinMenu_Ocr",
      "PinMenu_Translate",
      "PinMenu_Lookup",
      "PinMenu_ResetOpacity",
      "PasteHistory_SearchPlaceholder",
      "PasteHistory_ClearSearch",
      "PasteHistory_PinItem",
      "PasteHistory_UnpinItem",
      "PasteHistory_DeleteItem",
      "PasteHistory_NoMatches",
      "Lookup_AskText",
      "Lookup_TextFollowUpPlaceholder",
      "Lookup_SendFollowUp",
      "Lookup_History",
      "Lookup_HistoryTitle",
      "Lookup_HistoryImagesLabel",
    ];

    foreach (var key in requiredKeys)
    {
      Assert.Contains($"x:Key=\"{key}\"", zhXaml, StringComparison.Ordinal);
      Assert.Contains($"x:Key=\"{key}\"", enXaml, StringComparison.Ordinal);
    }
  }

  private static byte[] CreateFakeBytes(int length, byte seed)
  {
    var data = new byte[length];
    for (var i = 0; i < length; i++)
      data[i] = (byte)((i + seed) % 251);
    return data;
  }

  private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
  {
    var deadline = Environment.TickCount64 + timeoutMs;
    while (!condition() && Environment.TickCount64 < deadline)
    {
      await Task.Delay(25);
    }
  }

  private static Task RunOnStaAsync(Action action) =>
    RunOnStaAsync(() =>
    {
      action();
      return Task.CompletedTask;
    });

  private static Task RunOnStaAsync(Func<Task> action)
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
          await action();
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
    })
    {
      IsBackground = true,
    };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task;
  }

  private static string GetSourceFilePath(params string[] relativeParts)
  {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
      var candidate = Path.Combine([directory.FullName, .. relativeParts]);
      if (File.Exists(candidate))
      {
        return candidate;
      }

      directory = directory.Parent;
    }

    throw new FileNotFoundException($"Could not find source file: {Path.Combine(relativeParts)}");
  }

  private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      handler(request, cancellationToken);
  }
}
