using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupLatencyAndExchangeCacheTests : IDisposable
{
  private readonly string _tempDir;

  public LookupLatencyAndExchangeCacheTests()
  {
    _tempDir = Path.Combine(Path.GetTempPath(), $"transtools_lookup_enh_{Guid.NewGuid():N}");
    Directory.CreateDirectory(_tempDir);
  }

  [Fact]
  public void LatencyTracker_TracksPerModePassRates_PersistsAndClearsWithoutQueryContent()
  {
    var metricsPath = Path.Combine(_tempDir, "lookup_latency_metrics.json");
    var tracker = new LookupLatencyTracker(metricsPath);

    tracker.Record(LookupInputKind.SelectedText, 850, 1100);
    tracker.Record(LookupInputKind.SelectedText, 1950, 2300);
    tracker.Record(LookupInputKind.SelectedText, 2400, 2700);
    tracker.Record(LookupInputKind.SingleScreenshot, 1450, 1800);

    var reloaded = new LookupLatencyTracker(metricsPath);
    var summaries = reloaded.GetSummaries();

    var text = summaries.Single(s => s.Kind == LookupInputKind.SelectedText);
    var shot = summaries.Single(s => s.Kind == LookupInputKind.SingleScreenshot);
    var multi = summaries.Single(s => s.Kind == LookupInputKind.MultiRegion);

    Assert.Equal(3, text.Count);
    Assert.Equal(2, text.WithinTwoSecondsCount);
    Assert.Equal(66.7, text.PassRatePercent);
    Assert.Equal(2400, text.LastMs);

    Assert.Equal(1, shot.Count);
    Assert.Equal(100.0, shot.PassRatePercent);
    Assert.Equal(0, multi.Count);

    reloaded.Clear();
    Assert.All(reloaded.GetSummaries(), s => Assert.Equal(0, s.Count));
  }

  [Theory]
  [InlineData("", false, false)]
  [InlineData("…", false, false)]
  [InlineData("...", false, false)]
  [InlineData("水", false, false)]
  [InlineData("水星／汞", false, true)]
  [InlineData("这两条线索指向滑铁卢战役。", false, true)]
  [InlineData("水星", true, true)]
  public void IsMeaningfulConclusion_IgnoresPlaceholdersAndFragments(string summary, bool isFinal, bool expected)
  {
    Assert.Equal(expected, LookupLatencyTracker.IsMeaningfulConclusion(summary, isFinal));
  }

  [Fact]
  public async Task ExchangeRates_PersistsSameDayDiskCache_AndExpiresNextDay()
  {
    var cachePath = Path.Combine(_tempDir, "rates_cache.json");
    var calls = 0;
    using var http = new HttpClient(new StubHandler((request, _) =>
    {
      calls++;
      Assert.Equal("/v2/providers/bcbo/rate/BOB/USD", request.RequestUri!.AbsolutePath);
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}""", Encoding.UTF8, "application/json"),
      });
    }));

    var day1 = new DateOnly(2026, 12, 1);
    var first = new LookupExchangeRates(http, cachePath, () => day1);
    var fetched = await first.GetAsync("BOB", "USD", CancellationToken.None);
    Assert.NotNull(fetched);
    Assert.Equal(0.083963m, fetched!.Rate);
    Assert.Equal(1, calls);

    // New instance on the same day reads disk cache without making an HTTP call.
    var sameDay = new LookupExchangeRates(http, cachePath, () => day1);
    var cached = await sameDay.GetAsync("BOB", "USD", CancellationToken.None);
    Assert.NotNull(cached);
    Assert.Equal(fetched.Rate, cached!.Rate);
    Assert.Equal(fetched.Date, cached.Date);
    Assert.Equal(1, calls);

    // Next day refreshes from network.
    var nextDay = new LookupExchangeRates(http, cachePath, () => day1.AddDays(1));
    var refreshed = await nextDay.GetAsync("BOB", "USD", CancellationToken.None);
    Assert.NotNull(refreshed);
    Assert.Equal(2, calls);
  }

  [Fact]
  public async Task ExchangeRates_FallsBackToOpenErApi_WhenFrankfurterDoesNotSupportPair()
  {
    var cachePath = Path.Combine(_tempDir, "fallback_cache.json");
    var requestedHosts = new List<string>();
    using var http = new HttpClient(new StubHandler((request, _) =>
    {
      requestedHosts.Add(request.RequestUri!.Host);
      if (request.RequestUri.Host == "api.frankfurter.dev")
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

      Assert.Equal("open.er-api.com", request.RequestUri.Host);
      Assert.Equal("/v6/latest/BOB", request.RequestUri.AbsolutePath);
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(
          """
          {
            "result": "success",
            "time_last_update_utc": "Tue, 01 Dec 2026 00:02:31 +0000",
            "base_code": "BOB",
            "rates": { "CNY": 0.6087, "USD": 0.08396 }
          }
          """, Encoding.UTF8, "application/json"),
      });
    }));

    var rates = new LookupExchangeRates(http, cachePath, () => new DateOnly(2026, 12, 1));
    var result = await rates.GetAsync("BOB", "CNY", CancellationToken.None);

    Assert.NotNull(result);
    Assert.Equal(0.6087m, result!.Rate);
    Assert.Equal(new DateOnly(2026, 12, 1), result.Date);
    Assert.Equal("ExchangeRate-API", result.Source.Title);
    Assert.Equal(["api.frankfurter.dev", "open.er-api.com"], requestedHosts);
  }

  [Fact]
  public Task LookupController_RecordsLatencyForTextAndMultiRegionQueries() => RunOnStaAsync(async () =>
  {
    var metricsPath = Path.Combine(_tempDir, "controller_latency.json");
    var tracker = new LookupLatencyTracker(metricsPath);
    var settingsPath = Path.Combine(_tempDir, "settings.json");
    var settings = new SettingsService(settingsPath);
    settings.Settings.Lookup.KeyProtected = SecretProtector.ProtectString("test-key");

    using var http = new HttpClient(new StubHandler((_, _) =>
      Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(
          "data: {\"choices\":[{\"delta\":{\"content\":\"这两处线索指向滑铁卢战役。\\n\"}}]}\n\ndata: [DONE]\n",
          Encoding.UTF8, "text/event-stream"),
      })));

    var queryService = new LookupQueryService(http);
    using var controller = new LookupController(
      settings,
      captureText: _ => Task.FromResult<string?>("Mercury"),
      captureRegions: _ => Task.FromResult<IReadOnlyList<LookupScreenshot>>(
      [
        new LookupScreenshot(new Rectangle(0, 0, 20, 20), CreateSampleBitmap()),
        new LookupScreenshot(new Rectangle(40, 0, 20, 20), CreateSampleBitmap()),
      ]),
      showStatus: _ => { },
      queries: queryService,
      recordVoice: (_, _, _, _) => Task.FromResult<byte[]?>(null),
      createBubble: () => new LookupBubbleWindow(settings.Settings.Lookup, settings.Settings.Bubble),
      latencyTracker: tracker);

    await controller.StartAsync(preferText: true);
    await controller.StartAsync(preferText: false);

    var summaries = tracker.GetSummaries();
    Assert.Equal(1, summaries.Single(s => s.Kind == LookupInputKind.SelectedText).Count);
    Assert.Equal(1, summaries.Single(s => s.Kind == LookupInputKind.MultiRegion).Count);
    Assert.Equal(0, summaries.Single(s => s.Kind == LookupInputKind.SingleScreenshot).Count);
  });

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

  private static BitmapSource CreateSampleBitmap()
  {
    var bmp = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[4 * 4 * 4], 16);
    bmp.Freeze();
    return bmp;
  }

  public void Dispose()
  {
    try { Directory.Delete(_tempDir, recursive: true); } catch { }
  }

  private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
