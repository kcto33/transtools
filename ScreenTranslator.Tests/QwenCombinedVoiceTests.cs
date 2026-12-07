using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class QwenCombinedVoiceTests
{
  [Fact]
  public async Task CombinedRequestSendsTheIndependentSelectionsAndReadsVoiceMetadataBeforeTheAnswer()
  {
    var settings = new LookupSettings
    {
      SpeechModel = "qwen3.8-omni-flash",
      KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N")),
    };
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = payload.RootElement;
      Assert.Equal("qwen3.8-omni-flash", body.GetProperty("model").GetString());
      Assert.False(body.GetProperty("enable_thinking").GetBoolean());
      Assert.False(body.GetProperty("enable_search").GetBoolean());
      Assert.True(body.GetProperty("stream").GetBoolean());
      Assert.Equal("text", body.GetProperty("modalities")[0].GetString());

      var content = body.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
      var images = content.Where(part => part.GetProperty("type").GetString() == "image_url")
        .Select(part => part.GetProperty("image_url").GetProperty("url").GetString());
      Assert.Equal(["data:image/png;base64,AQI=", "data:image/jpeg;base64,AwQ="], images);
      Assert.Contains(content, part => part.TryGetProperty("text", out var value) && value.GetString()!.Contains("earlier answer"));
      var audio = Assert.Single(content, part => part.GetProperty("type").GetString() == "input_audio");
      Assert.Equal("data:audio/wav;base64,UklGRg==", audio.GetProperty("input_audio").GetProperty("data").GetString());
      return StreamReply("[[AS", "R]] How much is the first dish in yuan?\n", "[[FX BOB 130]]\n", "第一道菜标价 130 玻利维亚诺。\n", "第二张图是另一家店。");
    }));
    var qwen = new QwenLookupClient(client);
    var progress = new List<string>();

    var result = await qwen.AnswerVoiceAsync(settings, [new(null, [1, 2], "image/png"), new(null, [3, 4], "image/jpeg")],
      [new("earlier question", "earlier answer")], "RIFF"u8.ToArray(), "USD", true,
      progress.Add, progress.Add, amount => progress.Add(amount.Code), CancellationToken.None);

    Assert.Equal("How much is the first dish in yuan?", result.Transcript);
    Assert.Equal("第一道菜标价 130 玻利维亚诺。", result.Answer!.Summary);
    Assert.Equal("第二张图是另一家店。", result.Answer.Details);
    Assert.Equal([result.Transcript, "BOB", result.Answer.Summary], progress);
  }

  [Theory]
  [InlineData("[[ASR]] Which cities?\n[[MAX]]\nPossible but unverified.", true, false, false, "Which cities?")]
  [InlineData("[[ASR]] Which cities?\n[[SEARCH]]\nPossible but unverified.", false, true, false, "Which cities?")]
  [InlineData("[[ASR]] 今天京都的天气怎么样？\n京都有小雨。", false, true, false, "今天京都的天气怎么样？")]
  [InlineData("[[NO_SPEECH]]", false, false, true, null)]
  public void RoutingAndSilenceNeverAppearAsAnAnswer(string streamText, bool primary, bool internet, bool silent, string? transcript)
  {
    var result = QwenLookupClient.ParseVoiceAnswer(streamText, [], preview: true);
    Assert.Equal(transcript, result.Transcript);
    Assert.Equal(primary, result.NeedsPrimary);
    Assert.Equal(internet, result.NeedsInternet);
    Assert.Equal(silent, result.NoSpeech);
    Assert.Null(result.Answer);
  }

  [Fact]
  public void StreamPublishesAnIntactTranscriptAndFirstSentenceBeforeTheNextLine()
  {
    var partialSpeech = QwenLookupClient.ParseVoiceAnswer("[[ASR]] Which c", [], preview: true);
    Assert.Null(partialSpeech.Transcript);
    Assert.Null(partialSpeech.Answer);

    const string line = "这两张展单来自京都和拉巴斯。各自的";
    var ordinary = QwenLookupClient.ParseAnswer(line, [], preview: true);
    var voice = QwenLookupClient.ParseVoiceAnswer("[[ASR]] Which cities?\n" + line, [], preview: true);

    Assert.Equal("Which cities?", voice.Transcript);
    Assert.Equal("这两张展单来自京都和拉巴斯。", ordinary.Summary);
    Assert.Equal(ordinary.Summary, voice.Answer?.Summary);
  }

  [Fact]
  public void TodayInAQuestionAboutTheSelectedMenuDoesNotForceSearch()
  {
    var result = QwenLookupClient.ParseVoiceAnswer("[[ASR]] 这张图写的今日套餐是什么？\n炸猪排咖喱饭。", []);

    Assert.False(result.NeedsInternet);
    Assert.Equal("炸猪排咖喱饭。", result.Answer?.Summary);
  }

  [Theory]
  [InlineData("qwen3.8-omni-flash", true)]
  [InlineData("qwen3.5-omni-plus", true)]
  [InlineData("qwen3.8-omni-flash-realtime", false)]
  [InlineData("qwen3-asr-flash", false)]
  public void OnlyKnownChatModelsWithMixedAudioAndImageSupportUseTheCombinedPath(string model, bool expected)
  {
    Assert.Equal(expected, QwenLookupClient.SupportsCombinedVoice(new LookupSettings { SpeechModel = model }));
  }

  private static HttpResponseMessage StreamReply(params string[] segments)
  {
    var frames = segments.Select(content => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }));
    return new HttpResponseMessage(HttpStatusCode.OK)
    {
      Content = new StringContent(string.Join("\n\n", frames) + "\n\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream"),
    };
  }

  private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
