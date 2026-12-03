using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupVoiceQueryServiceTests
{
  private const string Omni = "qwen3.8-omni-flash";
  private const string Primary = "qwen4-max";
  private static readonly byte[] Audio = "RIFF"u8.ToArray();
  private static readonly LookupInput[] Selections =
    [new(null, [1, 2, 3], "image/png"), new("ticket"), new(null, [4, 5, 6], "image/jpeg")];

  [Fact]
  public async Task DirectVoiceLookupSendsTheRecordingAndSelectionsOnceAndUsesTheSpokenCurrency()
  {
    const string transcript = "这 100 日元换成多少人民币？";
    const string summary = "这里的车票要 100 日元。";
    var events = new ConcurrentQueue<string>();
    var posts = 0;
    var rateCalls = 0;
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      if (request.Method == HttpMethod.Get)
      {
        rateCalls++;
        Assert.Equal("/v2/rate/JPY/CNY", request.RequestUri!.AbsolutePath);
        Assert.Equal(transcript, Assert.Single(events));
        return JsonResponse("""{"date":"2026-12-02","base":"JPY","quote":"CNY","rate":0.05}""");
      }

      posts++;
      using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = json.RootElement;
      Assert.Equal(Omni, body.GetProperty("model").GetString());
      Assert.False(body.GetProperty("enable_search").GetBoolean());
      Assert.False(body.GetProperty("enable_thinking").GetBoolean());
      var content = GetContent(body);
      AssertSelections(content);
      Assert.Equal("data:audio/wav;base64,UklGRg==", Assert.Single(content, item => HasType(item, "input_audio"))
        .GetProperty("input_audio").GetProperty("data").GetString());
      return StreamResponse("[[ASR]] " + transcript + "\n", "[[FX JPY 100]]\n", summary + "\n");
    }));

    var result = await new LookupQueryService(client).QueryVoiceAsync(Settings(), Selections, [], Audio,
      "USD", true, events.Enqueue, events.Enqueue, CancellationToken.None);

    Assert.Equal(1, posts);
    Assert.Equal(1, rateCalls);
    Assert.Equal(transcript, result.Transcript);
    Assert.Equal(transcript, events.First());
    Assert.All(events.Skip(1), text => Assert.DoesNotContain("[[", text));
    Assert.Equal("≈ 5.00 人民币，这里的车票要 100 日元", result.Answer?.Summary);
    Assert.True(result.Answer?.CurrencyConverted);
  }

  [Theory]
  [InlineData("[[MAX]]", false)]
  [InlineData("[[SEARCH]]", true)]
  public async Task VoiceEscalationReusesTheTranscriptAndSelectionsWithoutUploadingTheAudioAgain(string marker, bool search)
  {
    const string transcript = "Compare the two menus against the sources.";
    const string summary = "这两张菜单对应不同的城市。";
    var events = new List<string>();
    var calls = 0;
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      calls++;
      using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = json.RootElement;
      var content = GetContent(body);
      AssertSelections(content);
      if (calls == 1)
      {
        Assert.Equal(Omni, body.GetProperty("model").GetString());
        Assert.Single(content, item => HasType(item, "input_audio"));
        return StreamResponse("[[ASR]] " + transcript + "\n", marker + "\n");
      }

      Assert.Equal(2, calls);
      Assert.Equal(Primary, body.GetProperty("model").GetString());
      Assert.Equal(search, body.GetProperty("enable_search").GetBoolean());
      Assert.DoesNotContain(content, item => HasType(item, "input_audio"));
      Assert.Contains(content, item => HasType(item, "text") &&
        item.GetProperty("text").GetString()!.Contains(transcript, StringComparison.Ordinal));
      Assert.Equal([transcript], events);
      return StreamResponse(summary + "\n");
    }));

    var result = await new LookupQueryService(client).QueryVoiceAsync(Settings(), Selections, [], Audio,
      "USD", true, events.Add, events.Add, CancellationToken.None);

    Assert.Equal(2, calls);
    Assert.Equal([transcript, summary], events);
    Assert.Equal(transcript, result.Transcript);
    Assert.Equal(summary, result.Answer?.Summary);
  }

  [Fact]
  public async Task VoiceWithNoSpeechDoesNotRunTranscriptionOrEscalationAgain()
  {
    var calls = 0;
    using var client = new HttpClient(new Handler((_, _) =>
    {
      calls++;
      return Task.FromResult(StreamResponse("[[NO_SPEECH]]\n"));
    }));
    var events = new List<string>();

    var result = await new LookupQueryService(client).QueryVoiceAsync(Settings(), Selections, [], Audio,
      "USD", true, events.Add, events.Add, CancellationToken.None);

    Assert.Equal(1, calls);
    Assert.Empty(events);
    Assert.Null(result.Transcript);
    Assert.Null(result.Answer);
  }

  [Fact]
  public async Task DedicatedTranscriptionProfileStillTranscribesFirstThenSendsOnlyTheTranscriptAndSelections()
  {
    const string transcript = "Which cities are shown?";
    var models = new List<string?>();
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = json.RootElement;
      models.Add(body.GetProperty("model").GetString());
      var content = GetContent(body);
      if (models.Count == 1)
      {
        Assert.Single(content, item => HasType(item, "input_audio"));
        Assert.DoesNotContain(content, item => HasType(item, "image_url"));
        return JsonResponse("""{"choices":[{"message":{"content":"Which cities are shown?"}}]}""");
      }

      AssertSelections(content);
      Assert.DoesNotContain(content, item => HasType(item, "input_audio"));
      return StreamResponse("画面是拉巴斯和京都。\n");
    }));
    var settings = Settings();
    settings.SpeechModel = LookupSettings.DefaultSpeechModel;

    var result = await new LookupQueryService(client).QueryVoiceAsync(settings, Selections, [], Audio,
      "USD", true, _ => { }, _ => { }, CancellationToken.None);

    Assert.Equal([LookupSettings.DefaultSpeechModel, Primary], models);
    Assert.Equal(transcript, result.Transcript);
    Assert.Equal("画面是拉巴斯和京都。", result.Answer?.Summary);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task MissingOrUnsupportedCombinedTranscriptFallsBackToAnAudioOnlyTranscription(bool unsupported)
  {
    const string transcript = "Which cities are shown?";
    const string summary = "画面是拉巴斯和京都。";
    var calls = 0;
    var events = new List<string>();
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      calls++;
      using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = json.RootElement;
      var content = GetContent(body);
      if (calls == 1)
      {
        Assert.Equal(Omni, body.GetProperty("model").GetString());
        AssertSelections(content);
        Assert.Single(content, item => HasType(item, "input_audio"));
        return unsupported
          ? new HttpResponseMessage(HttpStatusCode.BadRequest)
          : StreamResponse("Inadequate answer without transcription.\n");
      }
      if (calls == 2)
      {
        Assert.Equal(Omni, body.GetProperty("model").GetString());
        Assert.Single(content, item => HasType(item, "input_audio"));
        Assert.DoesNotContain(content, item => HasType(item, "image_url"));
        return StreamResponse(transcript);
      }

      Assert.Equal(3, calls);
      Assert.Equal(Primary, body.GetProperty("model").GetString());
      AssertSelections(content);
      Assert.DoesNotContain(content, item => HasType(item, "input_audio"));
      return StreamResponse(summary + "\n");
    }));

    var result = await new LookupQueryService(client).QueryVoiceAsync(Settings(), Selections, [], Audio,
      "USD", true, events.Add, events.Add, CancellationToken.None);

    Assert.Equal(3, calls);
    Assert.Equal([transcript, summary], events);
    Assert.Equal(transcript, result.Transcript);
    Assert.Equal(summary, result.Answer?.Summary);
  }

  private static LookupSettings Settings() => new()
  {
    Model = Primary,
    QuickModel = Omni,
    SpeechModel = Omni,
    KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N")),
  };

  private static JsonElement[] GetContent(JsonElement body) => body.GetProperty("messages")
    .EnumerateArray().Single(message => message.GetProperty("role").GetString() == "user")
    .GetProperty("content").EnumerateArray().ToArray();

  private static bool HasType(JsonElement item, string type) => item.GetProperty("type").GetString() == type;

  private static void AssertSelections(JsonElement[] content)
  {
    var images = content.Where(item => HasType(item, "image_url"))
      .Select(item => item.GetProperty("image_url").GetProperty("url").GetString());
    Assert.Equal(["data:image/png;base64,AQID", "data:image/jpeg;base64,BAUG"], images);
    Assert.Contains(content, item => HasType(item, "text") && item.GetProperty("text").GetString()!.Contains("ticket"));
  }

  private static HttpResponseMessage JsonResponse(string value) => new(HttpStatusCode.OK)
  {
    Content = new StringContent(value, Encoding.UTF8, "application/json"),
  };

  private static HttpResponseMessage StreamResponse(params string[] deltas) => new(HttpStatusCode.OK)
  {
    Content = new StringContent(string.Concat(deltas.Select(content =>
      $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } })}\n\n")) +
      "data: [DONE]\n", Encoding.UTF8, "text/event-stream"),
  };

  private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
