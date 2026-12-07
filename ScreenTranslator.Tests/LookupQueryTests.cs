using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupQueryTests
{
  [Fact]
  public async Task CurrencyCodeShowsIdentityBeforeFetchingAndUsesTheDatedOfficialRate()
  {
    var calls = 0;
    var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseRate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      calls++;
      Assert.Equal(HttpMethod.Get, request.Method);
      Assert.Equal("/v2/providers/bcbo/rate/BOB/USD", request.RequestUri!.AbsolutePath);
      sent.SetResult();
      await releaseRate.Task.WaitAsync(ct);
      return JsonResponse("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}""");
    }));
    var lookup = new LookupQueryService(http);
    var shown = string.Empty;
    var settings = new LookupSettings();

    var pending = lookup.QueryAsync(settings, [new LookupInput("BOB130")], [], null, "USD", true,
      value => shown = value, CancellationToken.None);
    await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Assert.Equal("130 玻利维亚诺", shown);
    releaseRate.SetResult();

    var result = await pending;
    Assert.Equal("130 玻利维亚诺 ≈ 10.92 美元", result.Summary);
    Assert.Contains("2026-12-01", result.Details);
    Assert.True(result.CurrencyConverted);
    Assert.Single(result.Sources!);

    var cached = await lookup.QueryAsync(settings, [new LookupInput("BOB 130")], [], null, "USD", true, _ => { }, CancellationToken.None);
    Assert.Equal(result.Summary, cached.Summary);
    Assert.Equal(1, calls);
  }

  [Fact]
  public async Task MixedSelectionUsesOneRequestWithIndependentImagesAndStreamsTheConclusion()
  {
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      Assert.Equal(HttpMethod.Post, request.Method);
      Assert.Equal("/compatible-mode/v1/chat/completions", request.RequestUri!.AbsolutePath);
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = payload.RootElement;
      Assert.False(body.GetProperty("enable_thinking").GetBoolean());
      Assert.False(body.GetProperty("enable_search").GetBoolean());
      Assert.True(body.GetProperty("stream").GetBoolean());
      var content = body.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
      var images = content.Where(item => item.GetProperty("type").GetString() == "image_url")
        .Select(item => item.GetProperty("image_url").GetProperty("url").GetString());
      Assert.Equal(["data:image/png;base64,AQID", "data:image/jpeg;base64,BAUG"], images);
      Assert.Contains(content, item => item.TryGetProperty("text", out var text) && text.GetString()!.Contains("拿破仑"));

      const string sse = """
        data: {"choices":[{"delta":{"reasoning_content":"ignored"}}]}

        data: {"choices":[{"delta":{"content":"这两处线索指向"}}]}

        data: {"choices":[{"delta":{"content":"滑铁卢战役。\n"}}]}

        data: {"search_info":{"search_results":[{"title":"Waterloo","url":"https://www.nam.ac.uk/explore/battle-waterloo"},{"title":"Ignored","url":"file:///test"}]},"choices":[]}

        data: {"choices":[{"delta":{"content":"战役发生在 1815 年。"}}]}

        data: [DONE]
        """;
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
      };
    }));
    var lookup = new LookupQueryService(http);
    var progress = new List<string>();

    var answer = await lookup.QueryAsync(CreateTestSettings(),
      [new LookupInput(null, [1, 2, 3], "image/png"), new LookupInput("拿破仑"), new LookupInput(null, [4, 5, 6], "image/jpeg")],
      [], null, "USD", true, progress.Add, CancellationToken.None);

    Assert.Equal("这两处线索指向滑铁卢战役。", answer.Summary);
    Assert.Equal(answer.Summary, Assert.Single(progress));
    Assert.Equal("战役发生在 1815 年。", answer.Details);
    Assert.Equal("Waterloo", Assert.Single(answer.Sources!).Title);
  }

  [Fact]
  public async Task VisualLookupEnablesSearchOnlyWhenTheModelNeedsCurrentInformation()
  {
    var calls = 0;
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      calls++;
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      Assert.Equal(calls == 2, payload.RootElement.GetProperty("enable_search").GetBoolean());
      Assert.Equal(calls == 1 ? "qwen3.8-omni-flash" : "primary", payload.RootElement.GetProperty("model").GetString());
      if (calls == 1)
        Assert.Equal("text", payload.RootElement.GetProperty("modalities")[0].GetString());
      var content = calls == 1 ? "[[SEARCH]]\n" : "<tool_call>\ninternal\n</tool_call>\n杭州今天有阵雨。\n";
      var data = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent($"data: {data}\n\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream"),
      };
    }));
    var lookup = new LookupQueryService(http);
    var progress = new List<string>();
    var settings = CreateTestSettings();
    settings.Model = "primary";
    settings.QuickModel = "qwen3.8-omni-flash";
    var result = await lookup.QueryAsync(settings, [new LookupInput(null, [1], "image/png")], [],
      null, "USD", true, progress.Add, CancellationToken.None);

    Assert.Equal(2, calls);
    Assert.Equal("杭州今天有阵雨。", result.Summary);
    Assert.Equal(result.Summary, Assert.Single(progress));
    Assert.Empty(result.Details);
  }

  [Fact]
  public async Task QuickModelFallsBackToPrimaryIfItIsOutOfQuota()
  {
    var models = new List<string?>();
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      models.Add(payload.RootElement.GetProperty("model").GetString());
      return models.Count == 1
        ? new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
          Content = new StringContent("""{"error":{"code":"insufficient_quota"}}"""),
        }
        : new HttpResponseMessage(HttpStatusCode.OK)
        {
          Content = new StringContent(EventData("午夜后抵达，+1 表示次日。") + "data: [DONE]\n"),
        };
    }));
    var lookup = new LookupQueryService(http);
    var settings = CreateTestSettings();
    settings.Model = "primary";
    settings.QuickModel = "quick";

    var answer = await lookup.QueryAsync(settings, [new LookupInput("Arrival 06:10 +1")], [],
      null, "USD", true, _ => { }, CancellationToken.None);

    Assert.Equal(["quick", "primary"], models);
    Assert.Contains("次日", answer.Summary);
  }

  [Fact]
  public async Task AnOrdinaryPlaceNameCannotTriggerAConversion()
  {
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      Assert.Equal(HttpMethod.Post, request.Method);
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var systemPrompt = payload.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
      Assert.DoesNotContain("[[FX", systemPrompt);
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(EventData("[[FX EUR 12.50]]\n达累斯萨拉姆是坦桑尼亚的港口城市。") + "data: [DONE]\n"),
      };
    }));
    var lookup = new LookupQueryService(http);

    var answer = await lookup.QueryAsync(CreateTestSettings(), [new LookupInput("Dar es Salaam")], [],
      null, "USD", true, _ => { }, CancellationToken.None);

    Assert.Equal("达累斯萨拉姆是坦桑尼亚的港口城市。", answer.Summary);
    Assert.False(answer.CurrencyConverted);
  }

  [Theory]
  [InlineData("Dune (2021)", false)]
  [InlineData("Arrives 06:10 +1", false)]
  [InlineData("公元1815年", false)]
  [InlineData("€12.50", true)]
  [InlineData("880円", true)]
  [InlineData("50元", true)]
  [InlineData("Bs. 130", true)]
  public void CurrencyDetectionIgnoresPlainDatesAndTimesWhileMatchingPrices(string text, bool expected)
  {
    Assert.Equal(expected, LookupCurrency.MayContainAmount(text));
  }

  [Fact]
  public async Task QuotaExhaustionIsReportedSeparatelyFromAnInvalidKey()
  {
    using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
    {
      Content = new StringContent("""{"error":{"code":"insufficient_quota","message":"Free quota exhausted."}}"""),
    })));
    var lookup = new LookupQueryService(http);

    var error = await Assert.ThrowsAsync<LookupException>(() => lookup.QueryAsync(CreateTestSettings(),
      [new LookupInput("Mercury")], [], null, "USD", true, _ => { }, CancellationToken.None));

    Assert.Equal("Lookup_QuotaUnavailable", error.MessageKey);
  }

  [Fact]
  public async Task VoiceUsesTheAsrEndpointAndNormalizesTheTranscription()
  {
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var root = payload.RootElement;
      Assert.Equal("qwen3-asr-flash", root.GetProperty("model").GetString());
      Assert.Equal("data:audio/wav;base64,UklGRg==", root.GetProperty("messages")[0].GetProperty("content")[0]
        .GetProperty("input_audio").GetProperty("data").GetString());
      Assert.True(root.GetProperty("asr_options").GetProperty("enable_itn").GetBoolean());
      return JsonResponse("""{"choices":[{"message":{"content":"  换成多少人民币？ "}}]}""");
    }));
    var service = new LookupQueryService(http);

    var question = await service.TranscribeAsync(CreateTestSettings(), "RIFF"u8.ToArray(), CancellationToken.None);
    Assert.Equal("换成多少人民币？", question);
    Assert.Equal("CNY", LookupCurrency.GetExplicitTarget(question));
  }

  [Fact]
  public void CurrencyPreferenceChangesAfterRepeatedExplicitRequests()
  {
    var settings = new LookupSettings();

    Assert.True(LookupCurrency.ObservePreference(settings, "CNY"));
    Assert.Equal("USD", settings.PreferredCurrency);
    LookupCurrency.ObservePreference(settings, "CNY");
    LookupCurrency.ObservePreference(settings, "USD");
    Assert.Equal(0, settings.PendingCurrencyCount);

    LookupCurrency.ObservePreference(settings, "CNY");
    LookupCurrency.ObservePreference(settings, "CNY");
    LookupCurrency.ObservePreference(settings, "CNY");
    Assert.Equal("CNY", settings.PreferredCurrency);
    Assert.Null(settings.PendingCurrency);
  }

  [Fact]
  public async Task ConfiguredOmniModelReadsAnAudioTranscriptFromItsTextStream()
  {
    using var http = new HttpClient(new Handler(async (request, ct) =>
    {
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var root = payload.RootElement;
      Assert.Equal("qwen3.8-omni-flash", root.GetProperty("model").GetString());
      Assert.True(root.GetProperty("stream").GetBoolean());
      Assert.False(root.GetProperty("enable_thinking").GetBoolean());
      Assert.Equal("text", root.GetProperty("modalities")[0].GetString());
      Assert.Equal("input_audio", root.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("type").GetString());
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(
          """
          data: {"choices":[{"delta":{"content":"这道招牌菜"}}]}

          data: {"choices":[{"delta":{"content":"有什么配料？"}}]}

          data: [DONE]
          """, Encoding.UTF8, "text/event-stream"),
      };
    }));

    var settings = CreateTestSettings();
    settings.SpeechModel = "qwen3.8-omni-flash";
    var service = new LookupQueryService(http);
    var question = await service.TranscribeAsync(settings, "RIFF"u8.ToArray(), CancellationToken.None);
    Assert.Equal("这道招牌菜有什么配料？", question);
  }

  [Fact]
  public async Task MenuSummaryShowsTheConvertedPriceBeforeTheDishDescription()
  {
    using var http = new HttpClient(new Handler((request, _) =>
    {
      if (request.Method == HttpMethod.Get)
        return Task.FromResult(JsonResponse("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}"""));

      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(
          """
          data: {"choices":[{"delta":{"content":"Pique macho 是牛肉香肠配薯条。\n[[FX BOB 130]]"}}]}

          data: [DONE]
          """, Encoding.UTF8, "text/event-stream"),
      });
    }));
    var lookup = new LookupQueryService(http);
    var answer = await lookup.QueryAsync(CreateTestSettings(), [new LookupInput(null, [1], "image/png")], [],
      null, "USD", true, _ => { }, CancellationToken.None);

    Assert.Equal("≈ 10.92 美元，Pique macho 是牛肉香肠配薯条", answer.Summary);
  }

  [Fact]
  public async Task MenuFetchesTheRateOnTheMarkerAndShowsThePriceWhileDetailsAreStillStreaming()
  {
    const string summary = "Pique macho 是牛肉香肠配薯条。";
    var marker = EventData("[[FX BOB 130]]");
    var conclusion = EventData("\n" + summary);
    var details = EventData("\n这是一道玻利维亚菜。") + "data: [DONE]\n";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var ct = timeout.Token;
    var rateRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowRate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowSummary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstShown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var priceShown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var rateRequests = 0;

    using var http = new HttpClient(new Handler(async (request, token) =>
    {
      if (request.Method == HttpMethod.Get)
      {
        rateRequests++;
        rateRequested.TrySetResult();
        await allowRate.Task.WaitAsync(token);
        return JsonResponse("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}""");
      }

      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StreamContent(new PausedReadStream(Encoding.UTF8.GetBytes(marker + conclusion + details),
          (Encoding.UTF8.GetByteCount(marker), allowSummary.Task),
          (Encoding.UTF8.GetByteCount(marker + conclusion), allowDetails.Task))),
      };
    }));
    var lookup = new LookupQueryService(http);
    var query = lookup.QueryAsync(CreateTestSettings(), [new LookupInput(null, [1], "image/png")], [], null, "USD", true,
      value =>
      {
        if (value.Contains("美元"))
          priceShown.TrySetResult(value);
        else
          firstShown.TrySetResult(value);
      }, ct);

    await rateRequested.Task.WaitAsync(ct);
    Assert.False(firstShown.Task.IsCompleted);
    allowSummary.SetResult();
    Assert.Equal(summary, await firstShown.Task.WaitAsync(ct));
    allowRate.SetResult();
    Assert.Equal("≈ 10.92 美元，Pique macho 是牛肉香肠配薯条", await priceShown.Task.WaitAsync(ct));
    Assert.False(query.IsCompleted);
    allowDetails.SetResult();

    var answer = await query;
    Assert.Equal(await priceShown.Task, answer.Summary);
    Assert.Contains("2026-12-01", answer.Details);
    Assert.Equal(1, rateRequests);
  }

  [Fact]
  public void IncompleteAndCompletedCurrencyMarkersStayOutOfTheBubble()
  {
    const string summary = "Pique macho 是牛肉香肠配薯条。";
    var partial = QwenLookupClient.ParseAnswer(summary + "\n[[FX BOB", [], preview: true);
    var complete = QwenLookupClient.ParseAnswer(summary + "\n[[FX BOB 130]]\n这是玻利维亚的菜。", []);

    Assert.Equal(summary, partial.Summary);
    Assert.Null(partial.Amount);
    Assert.Equal(new CurrencyAmount("BOB", 130), complete.Amount);
    Assert.Equal("这是玻利维亚的菜。", complete.Details);
  }

  [Theory]
  [InlineData(48, 125, true)]
  [InlineData(30, 125, false)]
  [InlineData(48, 185, false)]
  public void LocalMenuPreviewRequiresADominantPriceAndAnAlignedName(int featureHeight, int featureY, bool expected)
  {
    var price = LookupMenuPrice.FindFeaturedPrice([
      ("Pique macho", new RectangleF(20, 120, 275, 57)),
      ("BOB 130", new RectangleF(520, featureY, 110, featureHeight)),
      ("Sopa de maní", new RectangleF(20, 240, 202, 30)),
      ("BOB 35", new RectangleF(520, 240, 75, 30)),
    ]);

    if (expected)
    {
      Assert.Equal(new LookupMenuPrice("Pique macho", new CurrencyAmount("BOB", 130)), price);
      Assert.True(price!.IsNamedIn("Pique macho：牛肉薯条拼盘。"));
      Assert.False(price.IsNamedIn("Sopa de maní 是花生汤。"));
    }
    else
    {
      Assert.Null(price);
    }
  }

  [Theory]
  [InlineData("Carbonara", "€12,50", "EUR", 12.50)]
  [InlineData("Fish and Chips", "£18.50", null, 0)]
  [InlineData("Bibimbap", "₩12,000", null, 0)]
  [InlineData("Paella", "14,90 EUR", "EUR", 14.90)]
  [InlineData("Burger", "$20", null, 0)]
  [InlineData("Ramen", "¥880", null, 0)]
  public void LocalMenuPreviewSupportsUnambiguousCurrencySymbolsAndRejectsAmbiguousOnes(
    string dish, string priceText, string? expectedCode, double expectedAmount)
  {
    var price = LookupMenuPrice.FindFeaturedPrice([
      (dish, new RectangleF(20, 120, 260, 54)),
      (priceText, new RectangleF(480, 124, 130, 48)),
      ("Water", new RectangleF(20, 240, 120, 26)),
      ("EUR 3", new RectangleF(480, 240, 70, 26)),
      ("Tea", new RectangleF(20, 280, 100, 26)),
      ("EUR 4", new RectangleF(480, 280, 70, 26)),
    ]);

    if (expectedCode is null)
      Assert.Null(price);
    else
      Assert.Equal(new LookupMenuPrice(dish, new CurrencyAmount(expectedCode, (decimal)expectedAmount)), price);
  }

  [Fact]
  public async Task LocalMenuPreviewReplacesWithModelAnswerWhenDishDoesNotMatch()
  {
    var previewShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowModel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var ct = timeout.Token;

    using var http = new HttpClient(new Handler(async (request, token) =>
    {
      if (request.Method == HttpMethod.Get)
        return JsonResponse("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}""");

      await allowModel.Task.WaitAsync(token);
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(EventData("Sopa de maní 是玻利维亚花生汤。\n") + "data: [DONE]\n", Encoding.UTF8, "text/event-stream"),
      };
    }));
    var lookup = new LookupQueryService(http, (_, _) =>
      Task.FromResult<LookupMenuPrice?>(new LookupMenuPrice("Pique macho", new CurrencyAmount("BOB", 130))));
    var progress = new List<string>();

    var query = lookup.QueryAsync(CreateTestSettings(), [new LookupInput(null, [1], "image/png")], [], null, "USD", true,
      value =>
      {
        progress.Add(value);
        if (value.Contains("Pique macho"))
          previewShown.TrySetResult();
      }, ct);

    await previewShown.Task.WaitAsync(ct);
    allowModel.SetResult();
    var answer = await query;

    Assert.Equal(["≈ 10.92 美元，Pique macho", "Sopa de maní 是玻利维亚花生汤。"], progress);
    Assert.Equal("Sopa de maní 是玻利维亚花生汤。", answer.Summary);
    Assert.False(answer.CurrencyConverted);
  }

  [Theory]
  [InlineData("Pique macho 是牛肉香肠配薯条。", true, true)]
  [InlineData("Pique macho 是牛肉香肠配薯条。", true, false)]
  [InlineData("Sopa de maní 是花生汤。", false, false)]
  public async Task TheFinalModelAnswerUsesOnlyAMatchingLocalQuoteThatFinishesSoon(
    string summary, bool matchesLocalPrice, bool finishQuote)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    var ct = timeout.Token;
    var rateRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowRate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var rateCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstShown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var http = new HttpClient(new Handler(async (request, token) =>
    {
      if (request.Method == HttpMethod.Get)
      {
        rateRequested.TrySetResult();
        try
        {
          await allowRate.Task.WaitAsync(token);
          return JsonResponse("""{"date":"2026-12-01","base":"BOB","quote":"USD","rate":0.083963}""");
        }
        catch (OperationCanceledException)
        {
          rateCancelled.TrySetResult();
          throw;
        }
      }

      await rateRequested.Task.WaitAsync(token);
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(EventData(summary + "\n") + "data: [DONE]\n", Encoding.UTF8, "text/event-stream"),
      };
    }));
    var lookup = new LookupQueryService(http, (_, _) =>
      Task.FromResult<LookupMenuPrice?>(new LookupMenuPrice("Pique macho", new CurrencyAmount("BOB", 130))));

    var query = lookup.QueryAsync(CreateTestSettings(), [new LookupInput(null, [1], "image/png")], [], null, "USD", true,
      value => firstShown.TrySetResult(value), ct);

    Assert.Equal(summary, await firstShown.Task.WaitAsync(ct));
    if (matchesLocalPrice)
      Assert.NotSame(query, await Task.WhenAny(query, Task.Delay(80, ct)));
    if (finishQuote)
      allowRate.SetResult();

    var answer = await query.WaitAsync(ct);
    if (finishQuote)
    {
      Assert.Equal("≈ 10.92 美元，Pique macho 是牛肉香肠配薯条", answer.Summary);
      Assert.True(answer.CurrencyConverted);
      Assert.Contains("2026-12-01", answer.Details);
    }
    else
    {
      Assert.Equal(summary, answer.Summary);
      Assert.False(answer.CurrencyConverted);
      await rateCancelled.Task.WaitAsync(ct);
    }
  }

  [Fact]
  public async Task ModelRateCompletedBeforeSummaryShowsConvertedPriceOnFirstUpdateWithoutFlicker()
  {
    var marker = EventData("[[FX JPY 880]]\n");
    var summary = EventData("Katsu curry 是日式炸猪排咖喱饭。\n") + "data: [DONE]\n";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var ct = timeout.Token;
    var rateCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowSummary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    using var http = new HttpClient(new Handler((request, _) =>
    {
      if (request.Method == HttpMethod.Get)
      {
        rateCompleted.TrySetResult();
        return Task.FromResult(JsonResponse("""{"date":"2026-12-02","base":"JPY","quote":"USD","rate":0.0062405}"""));
      }

      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StreamContent(new PausedReadStream(Encoding.UTF8.GetBytes(marker + summary),
          (Encoding.UTF8.GetByteCount(marker), allowSummary.Task))),
      });
    }));
    var lookup = new LookupQueryService(http, (_, _) => Task.FromResult<LookupMenuPrice?>(null));
    var progress = new List<string>();

    var query = lookup.QueryAsync(CreateTestSettings(), [new LookupInput(null, [1], "image/png")], [], null, "USD", true,
      progress.Add, ct);

    await rateCompleted.Task.WaitAsync(ct);
    await Task.Delay(30, ct);
    allowSummary.SetResult();
    var answer = await query;

    Assert.Equal("≈ 5.49 美元，Katsu curry 是日式炸猪排咖喱饭", answer.Summary);
    Assert.Equal([answer.Summary], progress);
  }

  private static LookupSettings CreateTestSettings() => new()
  {
    KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N")),
  };

  private static HttpResponseMessage JsonResponse(string json) =>
    new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

  private static string EventData(string content) =>
    $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } })}\n\n";

  private sealed class PausedReadStream(byte[] content, params (int Offset, Task Ready)[] pauses) : MemoryStream(content)
  {
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
      foreach (var (offset, ready) in pauses)
      {
        if (Position < offset)
        {
          buffer = buffer[..Math.Min(buffer.Length, offset - (int)Position)];
          break;
        }
        await ready.WaitAsync(ct);
      }
      return await base.ReadAsync(buffer, ct);
    }
  }

  private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
