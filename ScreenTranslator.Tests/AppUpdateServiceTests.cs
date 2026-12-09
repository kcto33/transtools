using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class AppUpdateServiceTests
{
  private static readonly byte[] InstallerBytes = Encoding.UTF8.GetBytes("MZ verified update fixture");

  [Theory]
  [InlineData("v1.0.10", "1.0.9", true)]
  [InlineData("v1.0.11", "1.0.11", false)]
  [InlineData("v1.0.9", "1.0.11", false)]
  [InlineData("v1.1.0", "1.0.99", true)]
  public void ReleaseVersions_AreComparedNumerically_AndNeverDowngrade(string tag, string current, bool available)
  {
    var release = AppUpdateService.ParseRelease(ReleaseJson(tag), Version.Parse(current));
    Assert.Equal(available, release is not null);
  }

  [Theory]
  [InlineData(true, false)]
  [InlineData(false, true)]
  public void DraftsAndPrereleases_AreIgnored(bool draft, bool prerelease)
  {
    var json = ReleaseJson(draft: draft, prerelease: prerelease);
    Assert.Null(AppUpdateService.ParseRelease(json, new Version(1, 0, 11)));
  }

  [Theory]
  [InlineData("v1.0.12-preview")]
  [InlineData("latest")]
  [InlineData("v1.0.12.1")]
  public void UnsupportedReleaseTags_AreRejected(string tag) =>
    Assert.Throws<InvalidDataException>(() => AppUpdateService.ParseRelease(ReleaseJson(tag), new Version(1, 0, 11)));

  [Theory]
  [InlineData("http://github.com/kcto33/transtools/releases/download/v1.0.12/transtools-1.0.12-setup.exe")]
  [InlineData("https://example.com/kcto33/transtools/releases/download/v1.0.12/transtools-1.0.12-setup.exe")]
  [InlineData("https://github.com/another/repo/releases/download/v1.0.12/transtools-1.0.12-setup.exe")]
  [InlineData("https://github.com/kcto33/transtools/releases/download/v1.0.12/transtools-1.0.12-setup.exe?redirect=other")]
  public void InstallerMustComeFromThisRepositoryOverHttps(string url) =>
    Assert.Throws<InvalidDataException>(() => AppUpdateService.ParseRelease(ReleaseJson(url: url), new Version(1, 0, 11)));

  [Theory]
  [InlineData("")]
  [InlineData("sha256:abcd")]
  [InlineData("sha256:zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
  public void MissingOrInvalidDigest_BlocksInstallation(string digest) =>
    Assert.Throws<InvalidDataException>(() => AppUpdateService.ParseRelease(ReleaseJson(digest: digest), new Version(1, 0, 11)));

  [Theory]
  [InlineData(0)]
  [InlineData(536870913)]
  public void InstallerSize_IsBounded(long size) =>
    Assert.Throws<InvalidDataException>(() => AppUpdateService.ParseRelease(ReleaseJson(size: size), new Version(1, 0, 11)));

  [Fact]
  public async Task CheckDownloadAndHandshake_UseVerifiedInstallerAndPreserveTheSettingsProfile()
  {
    var root = CreateTestDirectory();
    ProcessStartInfo? launched = null;
    var requests = new List<Uri>();
    using var http = new HttpClient(new StubHandler((request, _) =>
    {
      requests.Add(request.RequestUri!);
      Assert.Contains("transtools/1.0.11", request.Headers.UserAgent.ToString());
      Assert.Null(request.Headers.Authorization);
      if (request.RequestUri!.Host == "api.github.com")
      {
        Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
        return Task.FromResult(JsonResponse(ReleaseJson()));
      }
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(InstallerBytes) });
    }));
    using var service = new AppUpdateService(http, new Version(1, 0, 11, 0), root, start =>
    {
      launched = start;
      var name = start.ArgumentList.Single(a => a.StartsWith("/UPDATEREADY="))[13..];
      using var ready = EventWaitHandle.OpenExisting(name);
      ready.Set();
    });

    await service.CheckAsync();
    Assert.Equal(AppUpdatePhase.Available, service.Status.Phase);
    Assert.True(await service.DownloadAsync());
    Assert.Equal(AppUpdatePhase.Ready, service.Status.Phase);
    Assert.Equal(100, service.Status.Progress);

    var settingsPath = Path.Combine(root, "配置 profile", "settings.json");
    Assert.True(await service.StartInstallerAsync(settingsPath));
    Assert.NotNull(launched);
    Assert.True(launched.UseShellExecute);
    Assert.Contains("/UPDATESETTINGS=" + settingsPath, launched.ArgumentList);
    Assert.Contains("/UPDATEPID=" + Environment.ProcessId, launched.ArgumentList);
    Assert.Contains("/NORESTART", launched.ArgumentList);
    Assert.DoesNotContain("/FORCECLOSEAPPLICATIONS", launched.ArgumentList);
    Assert.Equal(InstallerBytes, await File.ReadAllBytesAsync(launched.FileName));
    Assert.Equal(2, requests.Count);
  }

  [Theory]
  [InlineData("corrupt")]
  [InlineData("truncated")]
  [InlineData("oversized")]
  public async Task DamagedDownloads_AreNeverMarkedReadyOrLaunched(string damage)
  {
    var bytes = InstallerBytes.ToArray();
    if (damage == "corrupt") bytes[0] ^= 0xff;
    if (damage == "truncated") bytes = bytes[..^1];
    if (damage == "oversized") bytes = [.. bytes, 0];
    using var http = CreateHttp(bytes, claimExpectedSize: true);
    var launched = false;
    using var service = new AppUpdateService(http, new Version(1, 0, 11), CreateTestDirectory(), _ => launched = true);
    await service.CheckAsync();

    Assert.False(await service.DownloadAsync());
    Assert.Equal(AppUpdatePhase.Available, service.Status.Phase);
    Assert.Equal("Update_VerificationFailed", service.Status.ErrorKey);
    Assert.False(await service.StartInstallerAsync(Path.Combine(CreateTestDirectory(), "settings.json")));
    Assert.False(launched);
  }

  [Fact]
  public async Task InstallerIsReverifiedBeforeLaunch()
  {
    var root = CreateTestDirectory();
    var launched = false;
    using var http = CreateHttp(InstallerBytes);
    using var service = new AppUpdateService(http, new Version(1, 0, 11), root, _ => launched = true);
    await service.CheckAsync();
    Assert.True(await service.DownloadAsync());
    var installer = Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories).Single();
    var changed = InstallerBytes.ToArray();
    changed[0] ^= 0xff;
    await File.WriteAllBytesAsync(installer, changed);

    Assert.False(await service.StartInstallerAsync(Path.Combine(root, "settings.json")));
    Assert.Equal("Update_VerificationFailed", service.Status.ErrorKey);
    Assert.Equal(AppUpdatePhase.Available, service.Status.Phase);
    Assert.False(launched);
  }

  [Fact]
  public async Task MissingCachedInstaller_CanBeDownloadedAgain()
  {
    var root = CreateTestDirectory();
    using var http = CreateHttp(InstallerBytes);
    using var service = new AppUpdateService(http, new Version(1, 0, 11), root);
    await service.CheckAsync();
    Assert.True(await service.DownloadAsync());
    var installer = Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories).Single();
    File.Move(installer, installer + ".quarantined");
    Assert.False(await service.StartInstallerAsync(Path.Combine(root, "settings.json")));
    Assert.Equal(AppUpdatePhase.Available, service.Status.Phase);
    Assert.True(await service.DownloadAsync());
    Assert.Equal(AppUpdatePhase.Ready, service.Status.Phase);
  }

  [Fact]
  public async Task CancelledDownload_CanBeRetriedWithoutUsingPartialFiles()
  {
    var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var attempts = 0;
    using var http = new HttpClient(new StubHandler(async (request, ct) =>
    {
      if (request.RequestUri!.Host == "api.github.com") return JsonResponse(ReleaseJson());
      if (++attempts == 1)
      {
        downloadStarted.SetResult();
        await Task.Delay(Timeout.Infinite, ct);
      }
      return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(InstallerBytes) };
    }));
    using var service = new AppUpdateService(http, new Version(1, 0, 11), CreateTestDirectory());
    await service.CheckAsync();
    using var cancel = new CancellationTokenSource();
    var pending = service.DownloadAsync(cancel.Token);
    await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cancel.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    Assert.Equal(AppUpdatePhase.Available, service.Status.Phase);
    Assert.True(await service.DownloadAsync());
    Assert.Equal(AppUpdatePhase.Ready, service.Status.Phase);
  }

  [Fact]
  public async Task ConcurrentChecks_AreCoalesced_AndNetworkErrorsAreNonfatal()
  {
    var calls = 0;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var http = new HttpClient(new StubHandler(async (_, ct) =>
    {
      Interlocked.Increment(ref calls);
      entered.TrySetResult();
      await finish.Task.WaitAsync(ct);
      throw new HttpRequestException("Offline");
    }));
    using var service = new AppUpdateService(http, new Version(1, 0, 11), CreateTestDirectory());
    var first = service.CheckAsync();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await service.CheckAsync();
    finish.SetResult();
    await first;
    Assert.Equal(1, calls);
    Assert.Equal(AppUpdatePhase.Idle, service.Status.Phase);
    Assert.Equal("Update_CheckFailed", service.Status.ErrorKey);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task FailedOrUnreadyInstaller_LeavesUpdateReadyForRetry(bool throwOnLaunch)
  {
    using var http = CreateHttp(InstallerBytes);
    using var service = new AppUpdateService(http, new Version(1, 0, 11), CreateTestDirectory(), _ =>
    {
      if (throwOnLaunch) throw new System.ComponentModel.Win32Exception(1223);
    }, TimeSpan.FromMilliseconds(350));
    await service.CheckAsync();
    Assert.True(await service.DownloadAsync());
    Assert.False(await service.StartInstallerAsync(Path.Combine(CreateTestDirectory(), "settings.json")));
    Assert.Equal(AppUpdatePhase.Ready, service.Status.Phase);
    Assert.Equal("Update_InstallFailed", service.Status.ErrorKey);
  }

  [Fact]
  public void InstallerArguments_KeepCustomLocationModeAndUnicodeProfileSeparate()
  {
    var root = CreateTestDirectory();
    var profile = Path.Combine(root, "我的 settings & profile.json");
    var target = Path.Combine(root, "Programs with spaces");
    var start = AppUpdateInstaller.CreateStartInfo(Path.Combine(root, "setup.exe"), 1234,
      @"Local\transtools-update-ready-test", profile, target, allUsers: true);
    Assert.Contains("/DIR=" + target, start.ArgumentList);
    Assert.Contains("/ALLUSERS", start.ArgumentList);
    Assert.Contains("/UPDATESETTINGS=" + profile, start.ArgumentList);
    Assert.DoesNotContain("/CURRENTUSER", start.ArgumentList);
  }

  [Fact]
  public async Task AutomaticChecks_RespectThePreferenceAndCheckAgainWithoutRestartingTheApp()
  {
    var allowed = false;
    var calls = 0;
    var skipped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var checkedRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var http = new HttpClient(new StubHandler((_, _) =>
    {
      Interlocked.Increment(ref calls);
      checkedRelease.TrySetResult();
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }));
    using var service = new AppUpdateService(http, new Version(1, 0, 11), CreateTestDirectory());
    using var cancel = new CancellationTokenSource();
    var running = service.RunAutomaticChecksAsync(() =>
    {
      skipped.TrySetResult();
      return Volatile.Read(ref allowed);
    }, TimeSpan.Zero, TimeSpan.FromMilliseconds(30), cancel.Token);
    await skipped.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Assert.Equal(0, calls);
    Volatile.Write(ref allowed, true);
    await checkedRelease.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cancel.Cancel();
    await running;
    Assert.True(calls > 0);
  }

  [Fact]
  public async Task AtomicSettingsSave_PreservesProtectedCredentialsNotesSkinsAndUpdatePreference()
  {
    var path = Path.Combine(CreateTestDirectory(), "profile.json");
    var settings = new SettingsService(path);
    var protectedKey = SecretProtector.ProtectString(Guid.NewGuid().ToString("N"));
    settings.Settings.Providers["youdao"] = new ProviderSettings { AppId = "existing-app-id", AppSecretProtected = protectedKey };
    settings.Settings.Lookup.KeyProtected = protectedKey;
    settings.Settings.Bubble.BackgroundColor = "#010203";
    settings.Settings.FloatingNotes.SaveDirectory = Path.Combine(Path.GetDirectoryName(path)!, "notes");
    settings.Settings.CheckForUpdatesAutomatically = false;
    settings.Save();
    var before = await File.ReadAllTextAsync(path);
    await settings.SaveForUpdateAsync();
    Assert.Equal(before, await File.ReadAllTextAsync(path));

    var reloaded = new SettingsService(path);
    reloaded.Load();
    Assert.Equal(protectedKey, reloaded.Settings.Providers["youdao"].AppSecretProtected);
    Assert.Equal(protectedKey, reloaded.Settings.Lookup.KeyProtected);
    Assert.Equal(settings.Settings.FloatingNotes.SaveDirectory, reloaded.Settings.FloatingNotes.SaveDirectory);
    Assert.Equal("#010203", reloaded.Settings.Bubble.BackgroundColor);
    Assert.False(reloaded.Settings.CheckForUpdatesAutomatically);
    Assert.True(double.IsNaN(reloaded.Settings.FloatingNotes.LastLeft));
    Assert.True(double.IsNaN(reloaded.Settings.FloatingNotes.LastTop));
  }

  [Fact]
  public async Task FailedSettingsSave_DoesNotDamageThePreviousConfiguration()
  {
    var path = Path.Combine(CreateTestDirectory(), "settings.json");
    var settings = new SettingsService(path);
    settings.Save();
    var before = await File.ReadAllTextAsync(path);
    settings.Settings.Language = "zh-CN";
    await using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
      var error = await Record.ExceptionAsync(() => settings.SaveForUpdateAsync());
      Assert.True(error is IOException or UnauthorizedAccessException);
    }
    Assert.Equal(before, await File.ReadAllTextAsync(path));
  }

  [Fact]
  public void ExistingSettings_EnableAutomaticChecksWithoutReplacingOtherPreferences()
  {
    var path = Path.Combine(CreateTestDirectory(), "settings.json");
    File.WriteAllText(path, """{"Language":"zh-CN","DefaultTo":"ja","ClipboardHistoryMaxItems":8}""");
    var before = File.ReadAllText(path);
    var settings = new SettingsService(path);
    settings.Load();
    Assert.True(settings.Settings.CheckForUpdatesAutomatically);
    Assert.Equal("ja", settings.Settings.DefaultTo);
    Assert.Equal(8, settings.Settings.ClipboardHistoryMaxItems);
    Assert.Equal(before, File.ReadAllText(path));
  }

  [Fact]
  public async Task UpToDateCheck_PreservesLatestVersionAndReleaseNotes()
  {
    using var http = new HttpClient(new StubHandler((_, _) =>
      Task.FromResult(JsonResponse(ReleaseJson("v1.0.14")))));
    using var service = new AppUpdateService(http, new Version(1, 0, 14), CreateTestDirectory());

    await service.CheckAsync();

    Assert.Equal(AppUpdatePhase.UpToDate, service.Status.Phase);
    Assert.Null(service.Status.Release);
    Assert.Equal(new Version(1, 0, 14), service.Status.LatestVersion);
    Assert.Equal("Update test release notes", service.Status.LatestNotes);
  }

  [Fact]
  public void ExtractChangelogSection_AndEmbeddedNotes_ReturnMatchingVersionSection()
  {
    const string markdown = """
      # Changelog

      ## v1.0.15 (2026-12-10)
      - Next change

      ## v1.0.14 (2026-12-08)
      ### Heading
      - **Item**: detail

      ## v1.0.13 (2026-12-07)
      - Older change
      """;

    var extracted = AppUpdateService.ExtractChangelogSection(markdown, new Version(1, 0, 14));
    Assert.Equal("### Heading\n- **Item**: detail", extracted);

    var embedded = AppUpdateService.TryLoadEmbeddedReleaseNotes(new Version(1, 0, 14));
    Assert.False(string.IsNullOrWhiteSpace(embedded));
    Assert.Contains("双层悬浮图标工具栏", embedded);
  }

  private static HttpClient CreateHttp(byte[] bytes, bool claimExpectedSize = false) => new(new StubHandler((request, _) =>
  {
    if (request.RequestUri!.Host == "api.github.com") return Task.FromResult(JsonResponse(ReleaseJson()));
    var content = new ByteArrayContent(bytes);
    if (claimExpectedSize) content.Headers.ContentLength = InstallerBytes.Length;
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
  }));

  private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
  {
    Content = new StringContent(json, Encoding.UTF8, "application/json"),
  };

  private static string ReleaseJson(string tag = "v1.0.12", bool draft = false, bool prerelease = false,
    string? url = null, string? digest = null, long? size = null) => JsonSerializer.Serialize(new
  {
    tag_name = tag,
    draft,
    prerelease,
    body = "Update test release notes",
    assets = new[] { new
    {
      name = $"transtools-{tag.TrimStart('v')}-setup.exe",
      state = "uploaded",
      size = size ?? InstallerBytes.Length,
      digest = digest ?? "sha256:" + Convert.ToHexString(SHA256.HashData(InstallerBytes)),
      browser_download_url = url ?? $"https://github.com/kcto33/transtools/releases/download/{tag}/transtools-{tag.TrimStart('v')}-setup.exe",
    } },
  });

  internal static string CreateTestDirectory()
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(root.FullName, "ScreenTranslator", "ScreenTranslator.csproj")))
      root = root.Parent ?? throw new DirectoryNotFoundException("Repository root not found.");
    var path = Path.Combine(root.FullName, "artifacts", "app-update-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
  }

  private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      send(request, cancellationToken);
  }
}
