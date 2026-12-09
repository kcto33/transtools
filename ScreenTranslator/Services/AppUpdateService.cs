using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public sealed class AppUpdateService : IDisposable
{
  internal const string LatestReleaseUrl = "https://api.github.com/repos/kcto33/transtools/releases/latest";
  internal const long MaxInstallerSize = 512L * 1024 * 1024;
  private readonly HttpClient _http;
  private readonly bool _ownsHttp;
  private readonly string _cacheDirectory;
  private readonly Action<ProcessStartInfo> _launchInstaller;
  private readonly TimeSpan _installerReadyTimeout;
  private readonly CancellationTokenSource _lifetime = new();
  private readonly SemaphoreSlim _operation = new(1, 1);
  private AppUpdateStatus _status = new(AppUpdatePhase.Idle);
  private string? _installerPath;

  public Version CurrentVersion { get; }
  public AppUpdateStatus Status => Volatile.Read(ref _status);
  public event EventHandler? StatusChanged;

  public AppUpdateService()
    : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
      typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0),
      Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "transtools", "updates"))
  {
    _ownsHttp = true;
  }

  internal AppUpdateService(HttpClient http, Version currentVersion, string cacheDirectory,
    Action<ProcessStartInfo>? launchInstaller = null, TimeSpan? installerReadyTimeout = null)
  {
    _http = http;
    CurrentVersion = new Version(currentVersion.Major, currentVersion.Minor, Math.Max(0, currentVersion.Build));
    _cacheDirectory = Path.GetFullPath(cacheDirectory);
    _launchInstaller = launchInstaller ?? AppUpdateInstaller.Launch;
    _installerReadyTimeout = installerReadyTimeout ?? TimeSpan.FromMinutes(2);
  }

  public Task RunAutomaticChecksAsync(Func<bool> enabled, CancellationToken ct) =>
    RunAutomaticChecksAsync(enabled, TimeSpan.FromSeconds(10), TimeSpan.FromHours(6), ct);

  internal async Task RunAutomaticChecksAsync(Func<bool> enabled, TimeSpan initialDelay, TimeSpan interval, CancellationToken ct)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
    try
    {
      await Task.Delay(initialDelay, linked.Token).ConfigureAwait(false);
      using var timer = new PeriodicTimer(interval);
      do
      {
        if (enabled() && Status.Phase is AppUpdatePhase.Idle or AppUpdatePhase.UpToDate)
          await CheckAsync(linked.Token).ConfigureAwait(false);
      }
      while (await timer.WaitForNextTickAsync(linked.Token).ConfigureAwait(false));
    }
    catch (OperationCanceledException) when (linked.IsCancellationRequested)
    {
    }
  }

  public async Task CheckAsync(CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    if (!await _operation.WaitAsync(0, ct).ConfigureAwait(false))
      return;

    var previous = Status;
    try
    {
      if (previous.Phase is AppUpdatePhase.Ready or AppUpdatePhase.Installing)
        return;

      SetStatus(new(AppUpdatePhase.Checking, previous.Release, LatestVersion: previous.LatestVersion, LatestNotes: previous.LatestNotes));
      using var timeout = CreateTimeout(ct, TimeSpan.FromSeconds(30));
      using var request = CreateRequest(new Uri(LatestReleaseUrl));
      request.Headers.Accept.ParseAdd("application/vnd.github+json");
      using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
      if (response.StatusCode == HttpStatusCode.NotFound)
      {
        SetStatus(new(AppUpdatePhase.UpToDate, LatestVersion: previous.LatestVersion, LatestNotes: previous.LatestNotes));
        return;
      }
      response.EnsureSuccessStatusCode();
      var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
      var (release, latestVersion, latestNotes) = ParseLatestReleaseInfo(json, CurrentVersion);
      SetStatus(release is null
        ? new(AppUpdatePhase.UpToDate, LatestVersion: latestVersion, LatestNotes: latestNotes)
        : new(AppUpdatePhase.Available, release, LatestVersion: latestVersion, LatestNotes: latestNotes));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
    {
      SetStatus(previous);
      throw;
    }
    catch (Exception)
    {
      SetStatus(previous with { ErrorKey = "Update_CheckFailed" });
    }
    finally
    {
      _operation.Release();
    }
  }

  public async Task<bool> DownloadAsync(CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    if (!await _operation.WaitAsync(0, ct).ConfigureAwait(false))
      return false;

    var release = Status.Release;
    try
    {
      if (release is null || Status.Phase is not (AppUpdatePhase.Available or AppUpdatePhase.Ready))
        return false;
      if (Status.Phase == AppUpdatePhase.Ready && _installerPath is not null)
        return true;

      SetStatus(new(AppUpdatePhase.Downloading, release));
      using var timeout = CreateTimeout(ct, TimeSpan.FromMinutes(15));
      using var request = CreateRequest(release.DownloadUri);
      using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
      response.EnsureSuccessStatusCode();
      if (response.Content.Headers.ContentLength is long size && size != release.Size)
        throw new InvalidDataException("The installer size does not match the release.");

      var directory = Path.Combine(_cacheDirectory, Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(directory);
      var installer = Path.Combine(directory, $"transtools-{release.Version}-setup.exe");
      await using (var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
      await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
      using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
      {
        var buffer = new byte[81920];
        long total = 0;
        var lastPercent = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
          total += count;
          if (total > release.Size)
            throw new InvalidDataException("The installer is larger than expected.");
          hash.AppendData(buffer, 0, count);
          await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
          var percent = (int)(100 * total / release.Size);
          if (percent != lastPercent)
          {
            lastPercent = percent;
            SetStatus(new(AppUpdatePhase.Downloading, release, total));
          }
        }

        if (total != release.Size || !HashMatches(hash.GetHashAndReset(), release.Sha256))
          throw new InvalidDataException("The installer failed SHA-256 verification.");
      }

      _installerPath = installer;
      SetStatus(new(AppUpdatePhase.Ready, release, release.Size));
      return true;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
    {
      SetStatus(new(AppUpdatePhase.Available, release));
      throw;
    }
    catch (InvalidDataException)
    {
      SetStatus(new(AppUpdatePhase.Available, release, ErrorKey: "Update_VerificationFailed"));
      return false;
    }
    catch (Exception)
    {
      SetStatus(new(AppUpdatePhase.Available, release, ErrorKey: "Update_DownloadFailed"));
      return false;
    }
    finally
    {
      _operation.Release();
    }
  }

  public async Task<bool> StartInstallerAsync(string settingsPath, CancellationToken ct = default)
  {
    ct.ThrowIfCancellationRequested();
    if (!await _operation.WaitAsync(0, ct).ConfigureAwait(false))
      return false;

    var release = Status.Release;
    try
    {
      if (Status.Phase != AppUpdatePhase.Ready || release is null || _installerPath is null)
        return false;

      SetStatus(new(AppUpdatePhase.Installing, release, release.Size));
      using var timeout = CreateTimeout(ct, _installerReadyTimeout);
      // Keep a read-only handle until launch so the verified installer cannot be changed in between.
      await using var installer = new FileStream(_installerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
      if (installer.Length != release.Size || !HashMatches(await SHA256.HashDataAsync(installer, timeout.Token).ConfigureAwait(false), release.Sha256))
      {
        _installerPath = null;
        SetStatus(new(AppUpdatePhase.Available, release, ErrorKey: "Update_VerificationFailed"));
        return false;
      }

      var eventName = @"Local\transtools-update-ready-" + Guid.NewGuid().ToString("N");
      using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
      var target = AppUpdateInstaller.FindCurrentInstallation();
      var start = AppUpdateInstaller.CreateStartInfo(_installerPath, Environment.ProcessId, eventName,
        settingsPath, target.Directory, target.AllUsers);
      _launchInstaller(start);

      // Setup signals only after its initialization succeeds. Failed/cancelled launches keep the app running.
      while (!ready.WaitOne(0))
        await Task.Delay(100, timeout.Token).ConfigureAwait(false);
      return true;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
    {
      SetStatus(new(AppUpdatePhase.Ready, release));
      throw;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      _installerPath = null;
      SetStatus(new(AppUpdatePhase.Available, release, ErrorKey: "Update_VerificationFailed"));
      return false;
    }
    catch (Exception)
    {
      SetStatus(new(AppUpdatePhase.Ready, release, ErrorKey: "Update_InstallFailed"));
      return false;
    }
    finally
    {
      _operation.Release();
    }
  }

  internal static AppRelease? ParseRelease(string json, Version currentVersion) =>
    ParseLatestReleaseInfo(json, currentVersion).Update;

  internal static (AppRelease? Update, Version? LatestVersion, string? LatestNotes) ParseLatestReleaseInfo(
    string json,
    Version currentVersion)
  {
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
      return (null, null, null);
    var tag = root.GetProperty("tag_name").GetString() ?? "";
    var text = tag.StartsWith('v') ? tag[1..] : tag;
    if (text.Split('.') is not [var major, var minor, var patch] ||
        !int.TryParse(major, out _) || !int.TryParse(minor, out _) || !int.TryParse(patch, out _) ||
        !Version.TryParse(text, out var version))
      throw new InvalidDataException("The release has an invalid version.");

    var rawNotes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
    var notes = rawNotes.Length > 12000 ? rawNotes[..12000] : rawNotes;

    if (version <= currentVersion)
      return (null, version, notes);

    var expectedName = $"transtools-{version}-setup.exe";
    foreach (var asset in root.GetProperty("assets").EnumerateArray())
    {
      if (asset.GetProperty("name").GetString() != expectedName || asset.GetProperty("state").GetString() != "uploaded")
        continue;
      var size = asset.GetProperty("size").GetInt64();
      var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
      var url = asset.GetProperty("browser_download_url").GetString();
      if (size <= 0 || size > MaxInstallerSize || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
          digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit) ||
          !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
          uri.Host != "github.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
          uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
          uri.AbsolutePath != $"/kcto33/transtools/releases/download/{tag}/{expectedName}")
        throw new InvalidDataException("The release does not contain a verified installer.");

      var release = new AppRelease(version, uri, size, digest[7..], notes);
      return (release, version, notes);
    }
    throw new InvalidDataException("The release installer is not available yet.");
  }

  internal static string? TryLoadEmbeddedReleaseNotes(Version version)
  {
    try
    {
      using var stream = typeof(AppUpdateService).Assembly.GetManifestResourceStream("ScreenTranslator.CHANGELOG.md");
      if (stream is null)
        return null;
      using var reader = new StreamReader(stream);
      return ExtractChangelogSection(reader.ReadToEnd(), version);
    }
    catch
    {
      return null;
    }
  }

  internal static string? ExtractChangelogSection(string markdown, Version version)
  {
    if (string.IsNullOrWhiteSpace(markdown))
      return null;

    var build = Math.Max(0, version.Build);
    var targetHeader = $"## v{version.Major}.{version.Minor}.{build}";
    var capturing = false;
    var lines = new List<string>();

    foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
    {
      var trimmed = rawLine.TrimEnd();
      if (trimmed.StartsWith(targetHeader, StringComparison.OrdinalIgnoreCase) &&
          (trimmed.Length == targetHeader.Length || char.IsWhiteSpace(trimmed[targetHeader.Length])))
      {
        capturing = true;
        continue;
      }

      if (capturing && trimmed.StartsWith("## v", StringComparison.OrdinalIgnoreCase))
        break;

      if (capturing)
        lines.Add(trimmed);
    }

    var result = string.Join("\n", lines).Trim();
    return string.IsNullOrWhiteSpace(result) ? null : result;
  }

  private HttpRequestMessage CreateRequest(Uri uri)
  {
    var request = new HttpRequestMessage(HttpMethod.Get, uri);
    request.Headers.UserAgent.ParseAdd($"transtools/{CurrentVersion}");
    return request;
  }

  private CancellationTokenSource CreateTimeout(CancellationToken ct, TimeSpan timeout)
  {
    var source = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
    source.CancelAfter(timeout);
    return source;
  }

  private static bool HashMatches(byte[] actual, string expected) =>
    CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected));

  private void SetStatus(AppUpdateStatus status)
  {
    Volatile.Write(ref _status, status);
    StatusChanged?.Invoke(this, EventArgs.Empty);
  }

  public void Dispose()
  {
    _lifetime.Cancel();
    if (_ownsHttp)
      _http.Dispose();
  }
}
