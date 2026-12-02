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
      var content = calls == 1 ? "[[SEARCH]]\n" : "<tool_call>\ninternal\n</tool_call>\n杭州今天有阵雨。\n";
      var data = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent($"data: {data}\n\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream"),
      };
    }));
    var lookup = new LookupQueryService(http);
    var progress = new List<string>();
    var result = await lookup.QueryAsync(CreateTestSettings(), [new LookupInput(null, [1], "image/png")], [],
      null, "USD", true, progress.Add, CancellationToken.None);

    Assert.Equal(2, calls);
    Assert.Equal("杭州今天有阵雨。", result.Summary);
    Assert.Equal(result.Summary, Assert.Single(progress));
    Assert.Empty(result.Details);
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
  public async Task MenuSummaryAddsTheConvertedPriceAfterTheDishDescription()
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

    Assert.Equal("Pique macho 是牛肉香肠配薯条，≈ 10.92 美元", answer.Summary);
  }

  [Fact]
  public void IncompleteAndCompletedCurrencyMarkersStayOutOfTheBubble()
  {
    const string summary = "Pique macho 是牛肉香肠配薯条。";
    var partial = QwenLookupClient.ParseAnswer(summary + "\n[[FX BOB", [], onlyCompleteLines: true);
    var complete = QwenLookupClient.ParseAnswer(summary + "\n[[FX BOB 130]]\n这是玻利维亚的菜。", []);

    Assert.Equal(summary, partial.Summary);
    Assert.Null(partial.Amount);
    Assert.Equal(new CurrencyAmount("BOB", 130), complete.Amount);
    Assert.Equal("这是玻利维亚的菜。", complete.Details);
  }

  private static LookupSettings CreateTestSettings() => new()
  {
    KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N")),
  };

  private static HttpResponseMessage JsonResponse(string json) =>
    new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

  private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
