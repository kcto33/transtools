using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Translation;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class SharedAccessServiceTests
{
  [Fact]
  public async Task ActivationSurvivesALostResponseAndPreservesPersonalSettings()
  {
    var settings = CreateSettings();
    settings.Settings.ActiveProviderId = "mock";
    var ownerKey = SecretProtector.ProtectString("personal-qwen-key");
    settings.Settings.Lookup.KeyProtected = ownerKey;
    var requests = new List<JsonElement>();
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var body = json.RootElement.Clone();
      requests.Add(body);
      // The identity is durable before the invitation is redeemed.
      Assert.True(File.Exists(settings.SettingsPath));
      var saved = await File.ReadAllTextAsync(settings.SettingsPath, ct);
      Assert.DoesNotContain(body.GetProperty("device_token").GetString()!, saved);
      if (requests.Count == 1)
        throw new HttpRequestException("Connection lost after the server accepted activation");
      return Json(new { device_id = body.GetProperty("device_id").GetString(), configuration = Configuration() });
    }));
    var access = new SharedAccessService(settings, client);
    var invite = "tt-invite-" + new string('A', 43);

    await Assert.ThrowsAsync<SharedAccessException>(() => access.ActivateAsync("https://auth.example", invite, default));
    await access.ActivateAsync("https://auth.example", invite, default);

    Assert.Equal(requests[0].GetProperty("device_id").GetString(), requests[1].GetProperty("device_id").GetString());
    Assert.Equal(requests[0].GetProperty("device_token").GetString(), requests[1].GetProperty("device_token").GetString());
    Assert.True(access.IsEnabled);
    Assert.Equal("mock", settings.Settings.ActiveProviderId);
    Assert.Equal(ownerKey, settings.Settings.Lookup.KeyProtected);
    Assert.Null(settings.Settings.SharedAccess.PendingInviteHash);
    Assert.Equal("shared-youdao-secret", SecretProtector.UnprotectString(settings.Settings.SharedAccess.Youdao!.AppSecretProtected!));
    var persisted = await File.ReadAllTextAsync(settings.SettingsPath);
    Assert.DoesNotContain("shared-youdao-secret", persisted);
    Assert.DoesNotContain(invite, persisted);
    Assert.DoesNotContain(requests[1].GetProperty("device_token").GetString()!, persisted);
  }

  [Fact]
  public async Task ConcurrentLookupsShareOneRefreshAndNormalQueriesDoNotContactTheAuthorizationServer()
  {
    var settings = CreateActivatedSettings();
    var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    var authorizations = 0;
    using var client = new HttpClient(new Handler(async (request, ct) =>
    {
      Assert.Equal("auth.example", request.RequestUri!.Host);
      Assert.StartsWith("tt-device-", request.Headers.Authorization!.Parameter);
      Interlocked.Increment(ref authorizations);
      await Task.Delay(20, ct);
      return Credentials(now);
    }));
    var access = new SharedAccessService(settings, client, () => now);
    var originalKey = settings.Settings.Lookup.KeyProtected;
    var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => access.ResolveLookupAsync(settings.Settings.Lookup, default)));

    Assert.Equal(1, authorizations);
    Assert.All(results, value =>
    {
      Assert.Equal("st-unit-test", value.TemporaryApiKey);
      Assert.Null(value.KeyProtected);
      Assert.Equal("shared-primary-model", value.Model);
    });
    await access.ResolveLookupAsync(settings.Settings.Lookup, default);
    Assert.Equal(1, authorizations);
    Assert.Null(settings.Settings.Lookup.TemporaryApiKey);
    Assert.Equal(originalKey, settings.Settings.Lookup.KeyProtected);
    await settings.SaveForUpdateAsync();
    Assert.DoesNotContain("st-unit-test", await File.ReadAllTextAsync(settings.SettingsPath));
  }

  [Fact]
  public async Task FailedEarlyRefreshKeepsAnUnexpiredCredentialUsableButCannotUseItAfterExpiry()
  {
    var settings = CreateActivatedSettings();
    var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    var calls = 0;
    using var client = new HttpClient(new Handler((_, _) => Task.FromResult(
      ++calls == 1 ? Credentials(now) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
    var access = new SharedAccessService(settings, client, () => now);
    await access.WarmUpAsync(default);
    now = now.AddSeconds(220);
    await Assert.ThrowsAsync<SharedAccessException>(() => access.WarmUpAsync(default));

    Assert.Equal("st-unit-test", (await access.ResolveLookupAsync(settings.Settings.Lookup, default)).TemporaryApiKey);
    Assert.Equal(2, calls);
    now = now.AddSeconds(81);
    await Assert.ThrowsAsync<SharedAccessException>(() => access.ResolveLookupAsync(settings.Settings.Lookup, default));
    Assert.Equal(3, calls);
  }

  [Fact]
  public async Task ServerDateHandlesAClientClockThatIsAnHourBehind()
  {
    var settings = CreateActivatedSettings();
    var clientNow = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Credentials(clientNow.AddHours(1)))));
    var access = new SharedAccessService(settings, client, () => clientNow);
    Assert.Equal("st-unit-test", (await access.ResolveLookupAsync(settings.Settings.Lookup, default)).TemporaryApiKey);
  }

  [Fact]
  public async Task DisablingWhileARefreshIsInFlightDiscardsTheReturnedCredential()
  {
    var settings = CreateActivatedSettings();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var client = new HttpClient(new Handler(async (_, ct) =>
    {
      started.SetResult();
      await release.Task.WaitAsync(ct);
      return Credentials(DateTimeOffset.UtcNow);
    }));
    var access = new SharedAccessService(settings, client);
    var pending = access.ResolveLookupAsync(settings.Settings.Lookup, default);
    await started.Task;
    await access.DisableAsync(default);
    release.SetResult();
    await Assert.ThrowsAsync<SharedAccessException>(() => pending);
    Assert.Same(settings.Settings.Lookup, await access.ResolveLookupAsync(settings.Settings.Lookup, default));
    Assert.Equal("personal-model", settings.Settings.Lookup.Model);
  }

  [Theory]
  [InlineData("http://auth.example")]
  [InlineData("https://user:password@auth.example")]
  [InlineData("https://auth.example/api")]
  [InlineData("https://auth.example?token=test")]
  public void ActivationRejectsUnsafeServiceAddresses(string endpoint)
  {
    Assert.Throws<SharedAccessException>(() => SharedAccessService.GetServiceUri(endpoint, "v1/credentials"));
  }

  [Fact]
  public async Task RejectedCredentialsNeverFallBackToTheOwnersPersonalKey()
  {
    var settings = CreateActivatedSettings();
    using var auth = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
    var access = new SharedAccessService(settings, auth);
    var modelCalls = 0;
    using var inference = new HttpClient(new Handler((_, _) =>
    {
      modelCalls++;
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }));
    var qwen = new QwenLookupClient(inference, access);
    var error = await Assert.ThrowsAsync<SharedAccessException>(() => qwen.AnswerAsync(settings.Settings.Lookup,
      [new("selection", null, null)], [], null, "USD", true, _ => { }, _ => { }, false, default));
    Assert.Equal("Access_ActivationRequired", error.MessageKey);
    Assert.Equal(0, modelCalls);
  }

  [Fact]
  public async Task TextAndVoiceInferenceUseDirectProviderRequestsWithTemporaryCredentials()
  {
    var settings = CreateActivatedSettings();
    using var auth = new HttpClient(new Handler((_, _) => Task.FromResult(Credentials(DateTimeOffset.UtcNow))));
    var access = new SharedAccessService(settings, auth);
    var models = new List<string>();
    using var inference = new HttpClient(new Handler(async (request, ct) =>
    {
      Assert.Equal("dashscope.aliyuncs.com", request.RequestUri!.Host);
      Assert.Equal("st-unit-test", request.Headers.Authorization!.Parameter);
      using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
      var model = body.RootElement.GetProperty("model").GetString()!;
      models.Add(model);
      return Stream(model.Contains("omni") ? "[[ASR]] What is this?\nA model answer." : "A model answer.");
    }));
    var queries = new LookupQueryService(inference, sharedAccess: access);
    await queries.QueryAsync(settings.Settings.Lookup, [new("test", null, null)], [], null, "USD", false, _ => { }, false, default);
    var voice = await queries.QueryVoiceAsync(settings.Settings.Lookup, [new("test", null, null)], [],
      "RIFF"u8.ToArray(), "USD", false, _ => { }, _ => { }, default);
    Assert.Equal(["shared-primary-model", "qwen3.8-omni-flash"], models);
    Assert.Equal("What is this?", voice.Transcript);
  }

  [Fact]
  public async Task CachedSharedTranslationDoesNotReplacePersonalProviderConfiguration()
  {
    var settings = CreateActivatedSettings();
    settings.Settings.ActiveProviderId = "mock";
    var original = new ProviderSettings { AppId = "personal-app", AppSecretProtected = SecretProtector.ProtectString("personal-secret") };
    settings.Settings.Providers["youdao"] = original;
    settings.Settings.SharedAccess.Youdao = new ProviderSettings
    {
      AppId = "shared-app", AppSecretProtected = SecretProtector.ProtectString("shared-secret"),
    };
    var translation = new TranslationService(settings);
    Assert.IsType<YoudaoTranslationProvider>(translation.CreateProvider());
    await settings.SharedAccess.DisableAsync(default);
    Assert.IsType<MockTranslationProvider>(translation.CreateProvider());
    Assert.Same(original, settings.Settings.Providers["youdao"]);
  }

  private static SettingsService CreateSettings() => new(Path.Combine(AppContext.BaseDirectory,
    "shared-access-tests", Guid.NewGuid().ToString("N"), "settings.json"));

  private static SettingsService CreateActivatedSettings()
  {
    var settings = CreateSettings();
    settings.Settings.Lookup.Model = "personal-model";
    settings.Settings.Lookup.KeyProtected = SecretProtector.ProtectString("personal-qwen-key");
    settings.Settings.SharedAccess = new SharedAccessSettings
    {
      Enabled = true,
      Endpoint = "https://auth.example",
      DeviceId = Guid.NewGuid().ToString(),
      TokenProtected = SecretProtector.ProtectString("tt-device-" + new string('A', 43)),
      Lookup = new SharedLookupPreset { Model = "shared-primary-model", SpeechModel = "qwen3.8-omni-flash" },
    };
    return settings;
  }

  private static object Preset() => new
  {
    endpoint = "https://dashscope.aliyuncs.com/compatible-mode/v1",
    model = "shared-primary-model",
    quick_model = (string?)null,
    speech_model = "qwen3.8-omni-flash",
  };

  private static object Configuration() => new
  {
    lookup = Preset(),
    translation = new { provider = "youdao", endpoint = "https://openapi.youdao.com/api", app_id = "shared-app", app_secret = "shared-youdao-secret", domain = "general" },
  };

  private static HttpResponseMessage Credentials(DateTimeOffset now)
  {
    var response = Json(new { token = "st-unit-test", expires_at = now.ToUnixTimeSeconds() + 300, lookup = Preset() });
    response.Headers.Date = now;
    return response;
  }

  private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

  private static HttpResponseMessage Stream(string text)
  {
    var json = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });
    return new HttpResponseMessage(HttpStatusCode.OK)
    {
      Content = new StringContent("data: " + json + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
    };
  }

  private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
  }
}
