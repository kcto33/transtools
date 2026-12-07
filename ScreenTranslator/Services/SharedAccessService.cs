using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

internal sealed class SharedAccessException(string messageKey) : Exception(LocalizationService.S(messageKey))
{
  internal string MessageKey { get; } = messageKey;
}

internal sealed class SharedAccessService
{
  private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
  {
    AllowAutoRedirect = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    AutomaticDecompression = DecompressionMethods.All,
  });
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
  };
  private readonly SettingsService _settings;
  private readonly HttpClient _client;
  private readonly Func<DateTimeOffset> _now;
  private readonly SemaphoreSlim _refreshGate = new(1, 1);
  private CachedCredentials? _credentials;
  private int _generation;

  internal SharedAccessService(SettingsService settings, HttpClient? client = null, Func<DateTimeOffset>? now = null)
  {
    _settings = settings;
    _client = client ?? SharedClient;
    _now = now ?? (() => DateTimeOffset.UtcNow);
  }

  internal bool IsEnabled => _settings.Settings.SharedAccess.Enabled;
  internal bool HasTranslation => _settings.Settings.SharedAccess.Youdao is { AppId.Length: > 0, AppSecretProtected.Length: > 0 };

  internal async Task ActivateAsync(string endpoint, string inviteCode, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    var uri = GetServiceUri(endpoint, "v1/activate");
    var normalizedEndpoint = new Uri(uri, "/").AbsoluteUri.TrimEnd('/');
    var invite = inviteCode.Trim();
    if (!System.Text.RegularExpressions.Regex.IsMatch(invite, "^tt-invite-[A-Za-z0-9_-]{43}$"))
      throw new SharedAccessException("Access_InvalidInvite");

    var state = _settings.Settings.SharedAccess.Copy();
    var inviteHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(invite)));
    if (state.PendingInviteHash != inviteHash || state.PendingEndpoint != normalizedEndpoint ||
        string.IsNullOrEmpty(state.PendingTokenProtected))
    {
      state.PendingDeviceId = Guid.NewGuid().ToString();
      var token = "tt-device-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
      state.PendingTokenProtected = SecretProtector.ProtectString(token);
      state.PendingInviteHash = inviteHash;
      state.PendingEndpoint = normalizedEndpoint;
      _settings.Settings.SharedAccess = state;
      // Persist the retry identity before consuming an invitation on the server.
      await _settings.SaveForUpdateAsync(ct);
    }

    using var request = new HttpRequestMessage(HttpMethod.Post, uri)
    {
      Content = JsonContent.Create(new
      {
        invite_code = invite,
        device_id = state.PendingDeviceId,
        device_name = Environment.MachineName[..Math.Min(Environment.MachineName.Length, 80)],
        device_token = UnprotectToken(state.PendingTokenProtected),
      }),
    };
    var (activation, _) = await SendAsync<ActivationResponse>(request, ct).ConfigureAwait(false);
    if (activation.DeviceId != state.PendingDeviceId)
      throw new SharedAccessException("Access_Unavailable");
    var activated = ApplyConfiguration(state, activation.Configuration);
    activated.Endpoint = normalizedEndpoint;
    activated.DeviceId = state.PendingDeviceId;
    activated.TokenProtected = state.PendingTokenProtected;
    activated.Enabled = true;
    activated.PendingInviteHash = activated.PendingEndpoint = activated.PendingDeviceId = activated.PendingTokenProtected = null;
    _settings.Settings.SharedAccess = activated;
    InvalidateCredentials();
    await _settings.SaveForUpdateAsync(ct).ConfigureAwait(false);
  }

  internal async Task DisableAsync(CancellationToken ct)
  {
    var state = _settings.Settings.SharedAccess.Copy();
    state.Enabled = false;
    _settings.Settings.SharedAccess = state;
    InvalidateCredentials();
    await _settings.SaveForUpdateAsync(ct);
  }

  internal async Task ResumeAsync(CancellationToken ct)
  {
    ValidateActivation();
    var previous = _settings.Settings.SharedAccess;
    var next = previous.Copy();
    next.Enabled = true;
    _settings.Settings.SharedAccess = next;
    InvalidateCredentials();
    try
    {
      await RefreshConfigurationAsync(ct);
    }
    catch
    {
      _settings.Settings.SharedAccess = previous;
      InvalidateCredentials();
      throw;
    }
  }

  internal LookupSettings ApplyLookupPreset(LookupSettings original)
  {
    if (!IsEnabled)
      return original;
    ValidateActivation();
    var preset = _settings.Settings.SharedAccess.Lookup ?? throw new SharedAccessException("Access_ActivationRequired");
    return original.WithSharedCredentials(preset, null);
  }

  internal async Task<LookupSettings> ResolveLookupAsync(LookupSettings original, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (!IsEnabled)
      return original;
    var credentials = Volatile.Read(ref _credentials);
    if (credentials is null || credentials.Identity != Identity() || credentials.ExpiresAt <= _now().AddSeconds(10))
      credentials = await RefreshCredentialsAsync(ct).ConfigureAwait(false);
    return original.WithSharedCredentials(credentials.Lookup, credentials.Token);
  }

  internal async Task WarmUpAsync(CancellationToken ct)
  {
    if (IsEnabled)
      await RefreshCredentialsAsync(ct).ConfigureAwait(false);
  }

  internal void ValidateActivation()
  {
    var state = _settings.Settings.SharedAccess;
    if (string.IsNullOrWhiteSpace(state.TokenProtected) || string.IsNullOrWhiteSpace(state.DeviceId))
      throw new SharedAccessException("Access_ActivationRequired");
    _ = GetServiceUri(state.Endpoint, "v1/credentials");
  }

  internal async Task RefreshConfigurationAsync(CancellationToken ct)
  {
    ValidateActivation();
    var identity = Identity();
    using var request = CreateAuthorizedRequest("v1/configuration");
    var (configuration, _) = await SendAsync<ClientConfiguration>(request, ct).ConfigureAwait(false);
    if (!IsEnabled || identity != Identity())
      return;
    _settings.Settings.SharedAccess = ApplyConfiguration(_settings.Settings.SharedAccess, configuration);
    await _settings.SaveForUpdateAsync(ct).ConfigureAwait(false);
  }

  internal async Task RunBackgroundRefreshAsync(CancellationToken ct)
  {
    try
    {
      while (!ct.IsCancellationRequested)
      {
        if (IsEnabled)
        {
          try
          {
            if (!HasTranslation || _settings.Settings.SharedAccess.ConfigurationCheckedAt < _now().AddHours(-6))
              await RefreshConfigurationAsync(ct).ConfigureAwait(false);
            await WarmUpAsync(ct).ConfigureAwait(false);
          }
          catch (OperationCanceledException) when (ct.IsCancellationRequested)
          {
            return;
          }
          catch (Exception ex) when (ex is SharedAccessException or System.IO.IOException or UnauthorizedAccessException)
          {
            // Keep valid in-memory credentials usable; the next background tick retries silently.
          }
        }
        await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      // Normal application shutdown.
    }
  }

  private async Task<CachedCredentials> RefreshCredentialsAsync(CancellationToken ct)
  {
    await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      ValidateActivation();
      var identity = Identity();
      var generation = Volatile.Read(ref _generation);
      var existing = Volatile.Read(ref _credentials);
      if (existing is not null && existing.Identity == identity && existing.ExpiresAt > _now().AddSeconds(90))
        return existing;

      using var request = CreateAuthorizedRequest("v1/credentials");
      var (response, serverTime) = await SendAsync<CredentialsResponse>(request, ct).ConfigureAwait(false);
      if (response.ExpiresAt <= 0 || response.ExpiresAt > 253402300799)
        throw new SharedAccessException("Access_Unavailable");
      var lifetime = DateTimeOffset.FromUnixTimeSeconds(response.ExpiresAt) - (serverTime ?? _now());
      if (string.IsNullOrWhiteSpace(response.Token) || !response.Token.StartsWith("st-", StringComparison.Ordinal) ||
          lifetime.TotalSeconds <= 15 || lifetime.TotalSeconds > 1830)
        throw new SharedAccessException("Access_Unavailable");
      ValidatePreset(response.Lookup);
      if (!IsEnabled || generation != Volatile.Read(ref _generation) || identity != Identity())
        throw new SharedAccessException("Access_ActivationRequired");
      var result = new CachedCredentials(identity, response.Token, _now().Add(lifetime).AddSeconds(-5), response.Lookup);
      Volatile.Write(ref _credentials, result);
      return result;
    }
    finally
    {
      _refreshGate.Release();
    }
  }

  private SharedAccessSettings ApplyConfiguration(SharedAccessSettings previous, ClientConfiguration configuration)
  {
    if (configuration is null)
      throw new SharedAccessException("Access_Unavailable");
    ValidatePreset(configuration.Lookup);
    var provider = configuration.Translation;
    if (provider is null || provider.Provider != "youdao" || string.IsNullOrWhiteSpace(provider.AppId) ||
        string.IsNullOrWhiteSpace(provider.AppSecret))
      throw new SharedAccessException("Access_Unavailable");
    ValidateHttpsUri(provider.Endpoint);
    var next = previous.Copy();
    next.Lookup = configuration.Lookup;
    next.Youdao = new ProviderSettings
    {
      Endpoint = provider.Endpoint,
      AppId = provider.AppId,
      AppSecretProtected = SecretProtector.ProtectString(provider.AppSecret),
      Domain = provider.Domain,
    };
    next.ConfigurationCheckedAt = _now();
    return next;
  }

  private static void ValidatePreset(SharedLookupPreset? preset)
  {
    if (preset is null || string.IsNullOrWhiteSpace(preset.Model) || string.IsNullOrWhiteSpace(preset.SpeechModel))
      throw new SharedAccessException("Access_Unavailable");
    ValidateHttpsUri(preset.Endpoint);
  }

  private HttpRequestMessage CreateAuthorizedRequest(string path)
  {
    var state = _settings.Settings.SharedAccess;
    var request = new HttpRequestMessage(HttpMethod.Get, GetServiceUri(state.Endpoint, path));
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", UnprotectToken(state.TokenProtected));
    return request;
  }

  private async Task<(T Value, DateTimeOffset? ServerTime)> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
  {
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(20));
    try
    {
      using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
      if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
      {
        if (request.Method == HttpMethod.Get)
          InvalidateCredentials();
        throw new SharedAccessException(request.Method == HttpMethod.Post ? "Access_InvalidInvite" : "Access_ActivationRequired");
      }
      if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 65536)
        throw new SharedAccessException("Access_Unavailable");
      var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, timeout.Token).ConfigureAwait(false);
      return (value ?? throw new SharedAccessException("Access_Unavailable"), response.Headers.Date);
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or ArgumentOutOfRangeException ||
                               ex is OperationCanceledException && !ct.IsCancellationRequested)
    {
      throw new SharedAccessException("Access_Unavailable");
    }
  }

  internal static Uri GetServiceUri(string endpoint, string path)
  {
    var root = ValidateHttpsUri(endpoint);
    if (root.AbsolutePath.Trim('/') is not "")
      throw new SharedAccessException("Access_InvalidEndpoint");
    return new Uri(root.AbsoluteUri.TrimEnd('/') + "/" + path);
  }

  private static Uri ValidateHttpsUri(string? endpoint)
  {
    if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
        uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
      throw new SharedAccessException("Access_InvalidEndpoint");
    return uri;
  }

  private static string UnprotectToken(string? protectedToken)
  {
    try
    {
      var token = SecretProtector.UnprotectString(protectedToken ?? "");
      if (token.StartsWith("tt-device-", StringComparison.Ordinal) && token.Length == 53)
        return token;
    }
    catch (Exception ex) when (ex is CryptographicException or FormatException)
    {
      // Re-activation is required when a settings file belongs to another Windows account.
    }
    throw new SharedAccessException("Access_ActivationRequired");
  }

  private string Identity() => _settings.Settings.SharedAccess.Endpoint + "|" + _settings.Settings.SharedAccess.TokenProtected;

  private void InvalidateCredentials()
  {
    Interlocked.Increment(ref _generation);
    Volatile.Write(ref _credentials, null);
  }

  private sealed record CachedCredentials(string Identity, string Token, DateTimeOffset ExpiresAt, SharedLookupPreset Lookup);
  private sealed record ActivationResponse(string DeviceId, ClientConfiguration Configuration);
  private sealed record ClientConfiguration(SharedLookupPreset Lookup, TranslationConfiguration Translation);
  private sealed record TranslationConfiguration(string Provider, string Endpoint, string AppId, string AppSecret, string? Domain);
  private sealed record CredentialsResponse(string Token, long ExpiresAt, SharedLookupPreset Lookup);
}
