using System.Collections.Concurrent;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using WpfButton = System.Windows.Controls.Button;
using WpfItemsControl = System.Windows.Controls.ItemsControl;
using WpfMouse = System.Windows.Input.Mouse;
using WpfMouseButton = System.Windows.Input.MouseButton;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace ScreenTranslator.Tests;

public sealed class LookupControllerTests
{
  [Fact]
  public Task SelectedBrowserText_StartsATextQueryWithoutOpeningScreenshotSelection() => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture();
    fixture.Text.Enqueue("大语言模型");
    await fixture.Controller.StartAsync();

    var request = Assert.Single(fixture.Lookups);
    Assert.Contains(request.Text, text => text.Contains("大语言模型", StringComparison.Ordinal));
    Assert.Empty(request.Images);
    Assert.Equal(0, fixture.RegionCaptures);
    Assert.Empty(fixture.Errors);
  });

  [Fact]
  public Task SupplementCollectsAcrossWindowsAndSendsTogetherOnlyOnSubmit() => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture();
    fixture.Regions.Enqueue([MakeScreenshot(40, 200)]);
    await fixture.Controller.StartAsync(preferText: false);
    var originalImage = Assert.Single(Assert.Single(fixture.Lookups).Images);

    Click(fixture.Bubble, "AddSelectionButton");
    fixture.SwitchWindow(2);
    Assert.True(fixture.Bubble.IsVisible);
    Assert.False(Button(fixture.Bubble, "SubmitSelectionsButton").IsEnabled);

    fixture.Text.Enqueue("The eastern harbour");
    await fixture.Controller.StartAsync();
    fixture.SwitchWindow(3);
    fixture.Regions.Enqueue([MakeScreenshot(210, 370)]);
    await fixture.Controller.StartAsync(preferText: false);

    // Escape from the capture overlay leaves the previously staged text and image available.
    fixture.Regions.Enqueue([]);
    await fixture.Controller.StartAsync(preferText: false);
    Assert.True(fixture.Bubble.IsVisible);
    Assert.Single(fixture.Windows);
    Assert.Single(fixture.Lookups);
    Assert.True(Button(fixture.Bubble, "SubmitSelectionsButton").IsEnabled);

    Click(fixture.Bubble, "SubmitSelectionsButton");
    await fixture.WaitForAnswerAsync(2);

    var requests = fixture.Lookups.ToArray();
    Assert.Equal(2, requests.Length);
    Assert.Equal(2, requests[1].Images.Length);
    Assert.Equal(originalImage, requests[1].Images[0]);
    Assert.NotEqual(originalImage, requests[1].Images[1]);
    Assert.Contains(requests[1].Text, part => part.Contains("The eastern harbour", StringComparison.Ordinal));
    Assert.Empty(fixture.Errors);

    fixture.SwitchWindow(4);
    Assert.False(fixture.Bubble.IsVisible);
  });

  [Fact]
  public Task CancelSupplementDiscardsDraftAndKeepsTheOriginalSelection() => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture();
    fixture.Regions.Enqueue([MakeScreenshot(40, 210)]);
    await fixture.Controller.StartAsync(preferText: false);
    var originalImage = Assert.Single(Assert.Single(fixture.Lookups).Images);

    Click(fixture.Bubble, "AddSelectionButton");
    fixture.Text.Enqueue("Discard this location");
    await fixture.Controller.StartAsync();
    Click(fixture.Bubble, "PreviewSelectionsButton");
    var selections = SelectionList(fixture.Bubble);
    Assert.Equal(2, selections.Items.Count);
    RemoveSelection(fixture.Bubble, 0);
    RemoveSelection(fixture.Bubble, 0);
    Assert.Empty(selections.Items);
    Assert.False(Button(fixture.Bubble, "SubmitSelectionsButton").IsEnabled);
    Assert.Single(fixture.Lookups);

    Click(fixture.Bubble, "CancelSelectionsButton");
    Assert.True(fixture.Bubble.IsVisible);
    Assert.Equal("Answer 1", Label(fixture.Bubble, "Summary").Text);
    Assert.Single(fixture.Lookups);

    Click(fixture.Bubble, "AddSelectionButton");
    fixture.Text.Enqueue("Keep this location");
    await fixture.Controller.StartAsync();
    Click(fixture.Bubble, "SubmitSelectionsButton");
    await fixture.WaitForAnswerAsync(2);

    var second = fixture.Lookups.ToArray()[1];
    Assert.Equal(originalImage, Assert.Single(second.Images));
    Assert.Contains(second.Text, part => part.Contains("Keep this location", StringComparison.Ordinal));
    Assert.DoesNotContain(second.Text, part => part.Contains("Discard this location", StringComparison.Ordinal));
    Assert.Empty(fixture.Errors);
  });

  [Fact]
  public Task SubmitOmitsOnlyTheRemovedSelectionAndRetryKeepsTheSameSelections() => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture();
    fixture.Regions.Enqueue([MakeScreenshot(45, 210), MakeScreenshot(90, 290)]);
    await fixture.Controller.StartAsync(preferText: false);
    var original = Assert.Single(fixture.Lookups);

    Click(fixture.Bubble, "AddSelectionButton");
    Click(fixture.Bubble, "PreviewSelectionsButton");
    fixture.SwitchWindow(2);
    fixture.Regions.Enqueue([MakeScreenshot(145, 370)]);
    await fixture.Controller.StartAsync(preferText: false);
    fixture.Bubble.UpdateLayout();
    var selections = SelectionList(fixture.Bubble);
    Assert.True(selections.IsVisible);
    Assert.Equal(3, selections.Items.Count);

    RemoveSelection(fixture.Bubble, 1);
    Assert.Equal(2, selections.Items.Count);
    Assert.Single(fixture.Lookups);

    fixture.FailLookup(2);
    fixture.FailLookup(3);
    Click(fixture.Bubble, "SubmitSelectionsButton");
    await fixture.WaitForRetryAsync();

    Click(fixture.Bubble, "RetryLookupButton");
    await fixture.WaitForRetryAsync();
    Click(fixture.Bubble, "RetryLookupButton");
    await fixture.WaitForAnswerAsync(4);

    var requests = fixture.Lookups.ToArray();
    Assert.Equal(4, requests.Length);
    Assert.Equal(2, requests[1].Images.Length);
    Assert.Equal(original.Images[0], requests[1].Images[0]);
    Assert.DoesNotContain(original.Images[1], requests[1].Images);
    Assert.All(requests.Skip(2), retry =>
    {
      Assert.Equal(requests[1].Images, retry.Images);
      Assert.Equal(requests[1].Text, retry.Text);
    });
    Assert.Equal(2, fixture.RegionCaptures);
    Assert.False(Button(fixture.Bubble, "RetryLookupButton").IsVisible);
  });

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public Task RetryUsesRecognizedVoiceQuestionAndTheSameImagesWithoutRecordingAgain(bool requireSearch) => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture(combinedVoice: true) { RequireSearch = requireSearch };
    fixture.Regions.Enqueue([MakeScreenshot(50, 210), MakeScreenshot(180, 380)]);
    await fixture.Controller.StartAsync(preferText: false);
    var original = Assert.Single(fixture.Lookups);
    const string question = "What connects these two harbour towns?";
    fixture.Transcripts.Enqueue(question);
    fixture.FailLookup(requireSearch ? 3 : 2, afterTranscript: !requireSearch);

    RaiseMouseButton(fixture.Bubble, "VoiceButton", UIElement.PreviewMouseLeftButtonDownEvent);
    RaiseMouseButton(fixture.Bubble, "VoiceButton", UIElement.PreviewMouseLeftButtonUpEvent);
    await fixture.WaitForRetryAsync();
    Assert.Equal(question, Label(fixture.Bubble, "VoiceTranscriptText").Text);

    Click(fixture.Bubble, "RetryLookupButton");
    var retryNumber = requireSearch ? 4 : 3;
    await fixture.WaitForAnswerAsync(retryNumber);

    var requests = fixture.Lookups.ToArray();
    Assert.Equal(retryNumber, requests.Length);
    Assert.True(requests[1].HasAudio);
    Assert.Equal(original.Images, requests[1].Images);
    Assert.All(requests.Skip(2), request =>
    {
      Assert.False(request.HasAudio);
      Assert.Equal(requireSearch, request.SearchEnabled);
      Assert.Equal(original.Images, request.Images);
      Assert.Contains($"User's spoken question:\n{question}", request.Text);
      Assert.Contains(request.Text, part => part.Contains("Answer 1", StringComparison.Ordinal));
    });
    Assert.Equal(question, Label(fixture.Bubble, "VoiceTranscriptText").Text);
    _ = Assert.Single(fixture.Holds);
    Assert.Equal(1, fixture.TranscriptionCalls);
    Assert.Equal(1, fixture.RegionCaptures);
  });

  [Fact]
  public Task RetryReusesTheRecordingIfTheRequestFailedBeforeRecognition() => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture(combinedVoice: true);
    fixture.Regions.Enqueue([MakeScreenshot(70, 210)]);
    await fixture.Controller.StartAsync(preferText: false);
    const string question = "Where is this harbour?";
    fixture.Transcripts.Enqueue(question);
    fixture.FailLookup(2);

    RaiseMouseButton(fixture.Bubble, "VoiceButton", UIElement.PreviewMouseLeftButtonDownEvent);
    RaiseMouseButton(fixture.Bubble, "VoiceButton", UIElement.PreviewMouseLeftButtonUpEvent);
    await fixture.WaitForRetryAsync();
    Assert.Equal(0, fixture.TranscriptionCalls);

    Click(fixture.Bubble, "RetryLookupButton");
    await fixture.WaitForAnswerAsync(3);

    var requests = fixture.Lookups.ToArray();
    Assert.Equal(3, requests.Length);
    Assert.True(requests[1].HasAudio);
    Assert.True(requests[2].HasAudio);
    Assert.Equal(requests[1].Images, requests[2].Images);
    Assert.Equal(requests[1].Text, requests[2].Text);
    Assert.Equal(question, Label(fixture.Bubble, "VoiceTranscriptText").Text);
    _ = Assert.Single(fixture.Holds);
    Assert.Equal(1, fixture.TranscriptionCalls);
    Assert.Equal(1, fixture.RegionCaptures);
  });

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public Task VoiceRetryUsesTheSameImagesAndReplacesOnlyTheMisheardTurn(bool combinedVoice) => RunOnStaAsync(async () =>
  {
    using var fixture = new LookupFixture(combinedVoice);
    fixture.Regions.Enqueue([MakeScreenshot(50, 210), MakeScreenshot(180, 380)]);
    await fixture.Controller.StartAsync(preferText: false);
    var original = Assert.Single(fixture.Lookups);
    const string accepted = "Describe the harbour.";
    const string misheard = "Why do the birds move?";
    const string corrected = "Why do the boats move?";
    fixture.Transcripts.Enqueue(accepted);
    fixture.Transcripts.Enqueue(misheard);
    fixture.Transcripts.Enqueue(corrected);

    HoldAndRelease("VoiceButton", expectedTranscriptions: 0);
    await fixture.WaitForAnswerAsync(2);
    HoldAndRelease("VoiceButton", expectedTranscriptions: 1);
    await fixture.WaitForAnswerAsync(3);

    var transcript = Label(fixture.Bubble, "VoiceTranscriptText");
    Assert.False(transcript.IsVisible);
    Click(fixture.Bubble, "SummaryButton");
    fixture.Bubble.UpdateLayout();
    Assert.True(transcript.IsVisible);
    Assert.Equal(misheard, transcript.Text);
    Click(fixture.Bubble, "VoiceRetryButton");
    Assert.Equal(2, fixture.Holds.Count);
    Assert.Equal(2, fixture.TranscriptionCalls);

    HoldAndRelease("VoiceRetryButton", expectedTranscriptions: 2);
    await fixture.WaitForAnswerAsync(4);

    Assert.Equal(corrected, transcript.Text);
    Assert.Single(fixture.Windows);
    Assert.Equal(1, fixture.RegionCaptures);
    var requests = fixture.Lookups.ToArray();
    Assert.Equal(4, requests.Length);
    Assert.Equal(original.Images, requests[3].Images);
    if (combinedVoice)
    {
      Assert.All(requests.Skip(1), request => Assert.True(request.HasAudio));
      Assert.Equal(0, fixture.LegacyTranscriptionCalls);
    }
    else
    {
      Assert.All(requests, request => Assert.False(request.HasAudio));
      Assert.Equal(3, fixture.LegacyTranscriptionCalls);
      Assert.Contains($"User's spoken question:\n{corrected}", requests[3].Text);
    }
    Assert.Contains(requests[3].Text, part => part.Contains(accepted, StringComparison.Ordinal));
    Assert.DoesNotContain(requests[3].Text, part => part.Contains(misheard, StringComparison.Ordinal) ||
      part.Contains("Answer 3", StringComparison.Ordinal));
    Assert.Empty(fixture.Errors);

    void HoldAndRelease(string button, int expectedTranscriptions)
    {
      RaiseMouseButton(fixture.Bubble, button, UIElement.PreviewMouseLeftButtonDownEvent);
      Assert.Equal(expectedTranscriptions + 1, fixture.Holds.Count);
      Assert.False(fixture.Holds[^1].IsCompleted);
      Assert.Equal(expectedTranscriptions, fixture.TranscriptionCalls);
      RaiseMouseButton(fixture.Bubble, button, UIElement.PreviewMouseLeftButtonUpEvent);
    }
  });

  private static LookupScreenshot MakeScreenshot(byte shade, int left)
  {
    var pixels = Enumerable.Repeat(shade, 64).ToArray();
    var image = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Gray8, null, pixels, 8);
    image.Freeze();
    return new LookupScreenshot(new Rectangle(left, 180, 8, 8), image);
  }

  private static WpfTextBlock Label(LookupBubbleWindow bubble, string name) => (WpfTextBlock)bubble.FindName(name);

  private static WpfButton Button(LookupBubbleWindow bubble, string name) => (WpfButton)bubble.FindName(name);

  private static void Click(LookupBubbleWindow bubble, string name) =>
    Button(bubble, name).RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));

  private static WpfItemsControl SelectionList(LookupBubbleWindow bubble) =>
    (WpfItemsControl)bubble.FindName("SelectionPreviewList");

  private static void RemoveSelection(LookupBubbleWindow bubble, int index)
  {
    bubble.UpdateLayout();
    var row = SelectionList(bubble).ItemContainerGenerator.ContainerFromIndex(index);
    Assert.NotNull(row);
    var remove = Assert.Single(VisualDescendants(row).OfType<WpfButton>(), button =>
      AutomationProperties.GetAutomationId(button) == "RemoveLookupSelectionButton");
    Assert.True(remove.IsVisible && remove.IsEnabled);
    remove.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
  }

  private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
  {
    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
    {
      var child = VisualTreeHelper.GetChild(parent, i);
      yield return child;
      foreach (var descendant in VisualDescendants(child))
        yield return descendant;
    }
  }

  private static void RaiseMouseButton(LookupBubbleWindow bubble, string name, RoutedEvent routedEvent) =>
    Button(bubble, name).RaiseEvent(new WpfMouseButtonEventArgs(WpfMouse.PrimaryDevice, 0, WpfMouseButton.Left)
      { RoutedEvent = routedEvent });

  private static Task RunOnStaAsync(Func<Task> scenario)
  {
    var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      var dispatcher = Dispatcher.CurrentDispatcher;
      _ = dispatcher.InvokeAsync(async () =>
      {
        try
        {
          await scenario();
          completion.SetResult();
        }
        catch (Exception ex)
        {
          completion.SetException(ex);
        }
        finally
        {
          dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        }
      });
      Dispatcher.Run();
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
  }

  private sealed record LookupRequest(string[] Text, string[] Images, bool HasAudio, bool SearchEnabled);

  private sealed class LookupFixture : IDisposable
  {
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<int, bool> _failedRequests = new();
    private IntPtr _foreground = new(1);
    private int _legacyTranscriptions;
    private int _combinedTranscriptions;

    internal LookupFixture(bool combinedVoice = false)
    {
      var settings = new SettingsService();
      settings.Settings.Lookup.KeyProtected = SecretProtector.ProtectString(Guid.NewGuid().ToString("N"));
      if (combinedVoice)
        settings.Settings.Lookup.SpeechModel = "qwen3.8-omni-flash";
      _http = new HttpClient(new Handler(RespondAsync));
      var queries = new LookupQueryService(_http, (_, _) => Task.FromResult<LookupMenuPrice?>(null));
      Controller = new LookupController(settings,
        _ => Task.FromResult(Text.TryDequeue(out var value) ? value : null),
        _ =>
        {
          RegionCaptures++;
          return Task.FromResult(Regions.Dequeue());
        }, Errors.Add, queries, RecordAsync, () =>
        {
          var bubble = new LookupBubbleWindow(settings.Settings.Lookup, settings.Settings.Bubble, () => _foreground);
          Windows.Add(bubble);
          return bubble;
        });
    }

    internal LookupController Controller { get; }
    internal Queue<string?> Text { get; } = new();
    internal Queue<IReadOnlyList<LookupScreenshot>> Regions { get; } = new();
    internal ConcurrentQueue<string> Transcripts { get; } = new();
    internal ConcurrentQueue<LookupRequest> Lookups { get; } = new();
    internal List<string> Errors { get; } = [];
    internal List<Task<bool>> Holds { get; } = [];
    internal List<LookupBubbleWindow> Windows { get; } = [];
    internal LookupBubbleWindow Bubble => Assert.Single(Windows);
    internal int RegionCaptures { get; private set; }
    internal int LegacyTranscriptionCalls => Volatile.Read(ref _legacyTranscriptions);
    internal int TranscriptionCalls => LegacyTranscriptionCalls + Volatile.Read(ref _combinedTranscriptions);
    internal bool RequireSearch { get; init; }

    internal void FailLookup(int number, bool afterTranscript = false) =>
      Assert.True(_failedRequests.TryAdd(number, afterTranscript));

    internal void SwitchWindow(int handle)
    {
      _foreground = new IntPtr(handle);
      Bubble.ObserveMouseInput(NativeMethods.WM_LBUTTONDOWN, _foreground);
      Bubble.CheckForegroundWindow();
      Bubble.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    internal Task WaitForAnswerAsync(int number) =>
      WaitForAsync(() => Label(Bubble, "DetailsText").Text == $"Details {number}");

    internal Task WaitForRetryAsync() => WaitForAsync(() =>
    {
      var retry = Button(Bubble, "RetryLookupButton");
      return retry.IsVisible && retry.IsEnabled;
    });

    private async Task WaitForAsync(Func<bool> condition)
    {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
      while (!condition())
      {
        Assert.Empty(Errors);
        await Task.Delay(10, timeout.Token);
      }
    }

    private async Task<byte[]?> RecordAsync(Task<bool> release, Action started, Action _, CancellationToken ct)
    {
      Holds.Add(release);
      started();
      return await release.WaitAsync(ct) ? "RIFF"u8.ToArray() : null;
    }

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
      Assert.Equal(HttpMethod.Post, request.Method);
      using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var messages = body.RootElement.GetProperty("messages");
      if (messages.GetArrayLength() == 1)
      {
        var audio = messages[0].GetProperty("content")[0].GetProperty("input_audio").GetProperty("data").GetString();
        Assert.Equal("data:audio/wav;base64,UklGRg==", audio);
        Assert.True(Transcripts.TryDequeue(out var transcript));
        Interlocked.Increment(ref _legacyTranscriptions);
        return Response(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = transcript } } } }),
          "application/json");
      }

      var content = messages[1].GetProperty("content").EnumerateArray().ToArray();
      var audioPart = content.FirstOrDefault(part => part.GetProperty("type").GetString() == "input_audio");
      var hasAudio = audioPart.ValueKind != JsonValueKind.Undefined;
      var number = Lookups.Count + 1;
      var failed = _failedRequests.TryRemove(number, out var afterTranscript);
      string? combinedTranscript = null;
      if (hasAudio)
        Assert.Equal("data:audio/wav;base64,UklGRg==", audioPart.GetProperty("input_audio").GetProperty("data").GetString());
      if (hasAudio && (!failed || afterTranscript))
      {
        Assert.True(Transcripts.TryDequeue(out combinedTranscript));
        Interlocked.Increment(ref _combinedTranscriptions);
      }
      Lookups.Enqueue(new LookupRequest(
        content.Where(part => part.GetProperty("type").GetString() == "text")
          .Select(part => part.GetProperty("text").GetString()!).ToArray(),
        content.Where(part => part.GetProperty("type").GetString() == "image_url")
          .Select(part => part.GetProperty("image_url").GetProperty("url").GetString()!).ToArray(), hasAudio,
        body.RootElement.GetProperty("enable_search").GetBoolean()));
      if (failed)
      {
        if (!afterTranscript)
          return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        Assert.NotNull(combinedTranscript);
        return Response(StreamText($"[[ASR]] {combinedTranscript}\n") +
          "data: {\"error\":{\"message\":\"Simulated interruption\"}}\n\n", "text/event-stream");
      }

      var article = $"Answer {number}\nDetails {number}";
      if (combinedTranscript is not null)
      {
        if (RequireSearch)
          article = "[[SEARCH]]";
        article = $"[[ASR]] {combinedTranscript}\n{article}";
      }
      return Response(StreamText(article) + "data: [DONE]\n", "text/event-stream");
    }

    private static string StreamText(string article)
    {
      var data = JsonSerializer.Serialize(new
      {
        choices = new[] { new { delta = new { content = article } } },
      });
      return $"data: {data}\n\n";
    }

    private static HttpResponseMessage Response(string content, string mediaType) =>
      new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, mediaType) };

    public void Dispose()
    {
      Controller.Dispose();
      _http.Dispose();
    }
  }

  private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      respond(request, cancellationToken);
  }
}
