using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public enum ProxyStatusKind
{
  Checking,
  Healthy,
  Warning,
  Error,
}

public enum ProxyStatusReason
{
  Checking,
  Healthy,
  HealthyNoIp,
  DirectConnection,
  DirectIpRule,
  RegionMismatch,
  Unreachable,
}

public sealed record ProxyStatusSnapshot(
  ProxyStatusKind Kind,
  ProxyStatusReason Reason,
  string? CountryCode,
  string? IpAddress,
  int? LatencyMs,
  DateTimeOffset CheckedAt)
{
  public static ProxyStatusSnapshot CreateChecking() =>
    new(ProxyStatusKind.Checking, ProxyStatusReason.Checking, null, null, null, DateTimeOffset.Now);
}

public sealed class ProxyStatusProbeService : IDisposable
{
  internal const int MaxNotifyIconTextLength = 63;

  private static readonly Uri[] ConnectivityProbeUris =
  [
    new Uri("https://www.gstatic.com/generate_204"),
    new Uri("https://connectivitycheck.gstatic.com/generate_204"),
  ];
  private static readonly TimeSpan ConnectivityTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan IpEndpointTimeout = TimeSpan.FromSeconds(4.5);

  private static readonly (Uri Uri, IpPayloadFormat Format)[] IpEndpoints =
  [
    (new Uri("https://api.ip.sb/geoip"), IpPayloadFormat.Json),
    (new Uri("https://get.geojs.io/v1/ip/geo.json"), IpPayloadFormat.Json),
    (new Uri("https://api.country.is/"), IpPayloadFormat.Json),
    (new Uri("https://ipinfo.io/json"), IpPayloadFormat.Json),
    (new Uri("https://www.cloudflare.com/cdn-cgi/trace"), IpPayloadFormat.CloudflareTrace),
  ];

  private readonly HttpClient _http;
  private readonly bool _ownsHttpClient;
  private int _preferredIpEndpointIndex;

  public ProxyStatusProbeService()
    : this(CreateDefaultHandler(), ownsHandler: true)
  {
  }

  internal ProxyStatusProbeService(HttpMessageHandler handler, bool ownsHandler = false)
  {
    _http = new HttpClient(handler, disposeHandler: ownsHandler)
    {
      Timeout = Timeout.InfiniteTimeSpan,
    };
    _http.DefaultRequestHeaders.UserAgent.Clear();
    _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("transtools", "1.0"));
    _ownsHttpClient = true;
  }

  public async Task<ProxyStatusSnapshot> ProbeAsync(ProxyStatusSettings settings, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();

    var connectivityTask = ProbeOverseasConnectivityAsync(ct);
    var exitIpTask = ProbeExitIpAsync(ct);

    await Task.WhenAll(connectivityTask, exitIpTask).ConfigureAwait(false);

    var (connectivityOk, latencyMs) = await connectivityTask.ConfigureAwait(false);
    var exitInfo = await exitIpTask.ConfigureAwait(false);
    var expectedCountries = ProxyStatusSettings.ParseExpectedCountries(settings.ExpectedCountries);

    return Evaluate(connectivityOk, latencyMs, exitInfo?.CountryCode, exitInfo?.IpAddress, expectedCountries, DateTimeOffset.Now);
  }

  internal static ProxyStatusSnapshot Evaluate(
    bool connectivityOk,
    int? latencyMs,
    string? rawCountryCode,
    string? ipAddress,
    IReadOnlyList<string> expectedCountries,
    DateTimeOffset checkedAt)
  {
    var countryCode = NormalizeCountryCode(rawCountryCode);
    var normalizedIp = string.IsNullOrWhiteSpace(ipAddress) ? null : ipAddress.Trim();

    if (connectivityOk)
    {
      if (string.Equals(countryCode, "CN", StringComparison.OrdinalIgnoreCase))
      {
        return new ProxyStatusSnapshot(
          ProxyStatusKind.Warning,
          ProxyStatusReason.DirectIpRule,
          countryCode,
          normalizedIp,
          latencyMs,
          checkedAt);
      }

      if (countryCode is null)
      {
        return new ProxyStatusSnapshot(
          ProxyStatusKind.Healthy,
          ProxyStatusReason.HealthyNoIp,
          null,
          normalizedIp,
          latencyMs,
          checkedAt);
      }

      if (expectedCountries.Count > 0 &&
          !expectedCountries.Any(c => string.Equals(c, countryCode, StringComparison.OrdinalIgnoreCase)))
      {
        return new ProxyStatusSnapshot(
          ProxyStatusKind.Warning,
          ProxyStatusReason.RegionMismatch,
          countryCode,
          normalizedIp,
          latencyMs,
          checkedAt);
      }

      return new ProxyStatusSnapshot(
        ProxyStatusKind.Healthy,
        ProxyStatusReason.Healthy,
        countryCode,
        normalizedIp,
        latencyMs,
        checkedAt);
    }

    if (string.Equals(countryCode, "CN", StringComparison.OrdinalIgnoreCase))
    {
      return new ProxyStatusSnapshot(
        ProxyStatusKind.Warning,
        ProxyStatusReason.DirectConnection,
        countryCode,
        normalizedIp,
        null,
        checkedAt);
    }

    return new ProxyStatusSnapshot(
      ProxyStatusKind.Error,
      ProxyStatusReason.Unreachable,
      countryCode,
      normalizedIp,
      null,
      checkedAt);
  }

  public static string FormatTooltip(ProxyStatusSnapshot snapshot)
  {
    var statusLabel = snapshot.Reason switch
    {
      ProxyStatusReason.Checking => LocalizationService.GetString("ProxyTray_Status_Checking", "Checking proxy..."),
      ProxyStatusReason.Healthy => LocalizationService.GetString("ProxyTray_Status_Healthy", "Proxy OK"),
      ProxyStatusReason.HealthyNoIp => LocalizationService.GetString("ProxyTray_Status_HealthyNoIp", "Proxy OK (No IP)"),
      ProxyStatusReason.DirectConnection => LocalizationService.GetString("ProxyTray_Status_Direct", "Direct / Proxy Off"),
      ProxyStatusReason.DirectIpRule => LocalizationService.GetString("ProxyTray_Status_DirectIpRule", "IP Direct"),
      ProxyStatusReason.RegionMismatch => LocalizationService.GetString("ProxyTray_Status_RegionMismatch", "Region Changed"),
      ProxyStatusReason.Unreachable => LocalizationService.GetString("ProxyTray_Status_Unreachable", "Proxy Unreachable"),
      _ => "Proxy",
    };

    if (snapshot.Reason == ProxyStatusReason.Checking)
      return TruncateForNotifyIcon(statusLabel);

    var line1Parts = new List<string>(3) { statusLabel };
    if (!string.IsNullOrWhiteSpace(snapshot.CountryCode))
      line1Parts.Add(snapshot.CountryCode);
    if (snapshot.LatencyMs is { } ms)
      line1Parts.Add($"{ms}ms");

    var line1 = string.Join(" · ", line1Parts);
    if (string.IsNullOrWhiteSpace(snapshot.IpAddress))
      return TruncateForNotifyIcon(line1);

    var combined = $"{line1}\n{snapshot.IpAddress}";
    if (combined.Length <= MaxNotifyIconTextLength)
      return combined;

    // Preserve status + country + truncated IP within Windows 63-char NotifyIcon.Text limit.
    var compactLine1 = !string.IsNullOrWhiteSpace(snapshot.CountryCode)
      ? $"{statusLabel} · {snapshot.CountryCode}"
      : statusLabel;
    var compact = $"{compactLine1}\n{snapshot.IpAddress}";
    return TruncateForNotifyIcon(compact);
  }

  internal static string TruncateForNotifyIcon(string text)
  {
    if (string.IsNullOrEmpty(text) || text.Length <= MaxNotifyIconTextLength)
      return text;

    return text[..(MaxNotifyIconTextLength - 1)] + "…";
  }

  internal static (string? IpAddress, string? CountryCode)? ParseIpResponse(string body, IpPayloadFormat format)
  {
    if (string.IsNullOrWhiteSpace(body))
      return null;

    return format switch
    {
      IpPayloadFormat.Json => ParseJsonIpResponse(body),
      IpPayloadFormat.CloudflareTrace => ParseCloudflareTrace(body),
      _ => null,
    };
  }

  private async Task<(bool Ok, int? LatencyMs)> ProbeOverseasConnectivityAsync(CancellationToken ct)
  {
    foreach (var uri in ConnectivityProbeUris)
    {
      ct.ThrowIfCancellationRequested();

      using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeoutCts.CancelAfter(ConnectivityTimeout);

      var sw = Stopwatch.StartNew();
      try
      {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        sw.Stop();
        if (response.IsSuccessStatusCode)
        {
          return (true, Math.Max(1, (int)sw.ElapsedMilliseconds));
        }
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch
      {
        // Try next connectivity endpoint.
      }
    }

    return (false, null);
  }

  private async Task<(string? IpAddress, string? CountryCode)?> ProbeExitIpAsync(CancellationToken ct)
  {
    var startIndex = Volatile.Read(ref _preferredIpEndpointIndex);
    var count = IpEndpoints.Length;

    for (var offset = 0; offset < count; offset++)
    {
      ct.ThrowIfCancellationRequested();

      var index = (startIndex + offset) % count;
      var (uri, format) = IpEndpoints[index];

      using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeoutCts.CancelAfter(IpEndpointTimeout);

      try
      {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
          continue;

        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        var parsed = ParseIpResponse(body, format);
        if (parsed is { CountryCode: not null } || parsed is { IpAddress: not null })
        {
          Volatile.Write(ref _preferredIpEndpointIndex, index);
          return parsed;
        }
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch
      {
        // Try next fallback endpoint.
      }
    }

    return null;
  }

  private static (string? IpAddress, string? CountryCode)? ParseJsonIpResponse(string body)
  {
    try
    {
      using var doc = JsonDocument.Parse(body);
      if (doc.RootElement.ValueKind != JsonValueKind.Object)
        return null;

      var root = doc.RootElement;
      var ip = TryGetString(root, "ip") ?? TryGetString(root, "query");
      var country = NormalizeCountryCode(
        TryGetString(root, "country_code")
        ?? TryGetString(root, "country")
        ?? TryGetString(root, "countryCode")
        ?? TryGetString(root, "cc"));

      if (ip is null && country is null)
        return null;

      return (ip, country);
    }
    catch
    {
      return null;
    }
  }

  private static (string? IpAddress, string? CountryCode)? ParseCloudflareTrace(string body)
  {
    string? ip = null;
    string? country = null;

    foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
    {
      var eq = rawLine.IndexOf('=');
      if (eq <= 0)
        continue;

      var key = rawLine[..eq].Trim();
      var value = rawLine[(eq + 1)..].Trim();
      if (key.Equals("ip", StringComparison.OrdinalIgnoreCase))
        ip = string.IsNullOrWhiteSpace(value) ? null : value;
      else if (key.Equals("loc", StringComparison.OrdinalIgnoreCase))
        country = NormalizeCountryCode(value);
    }

    if (ip is null && country is null)
      return null;

    return (ip, country);
  }

  private static string? TryGetString(JsonElement obj, string propertyName)
  {
    if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
      return null;

    var value = prop.GetString()?.Trim();
    return string.IsNullOrEmpty(value) ? null : value;
  }

  private static string? NormalizeCountryCode(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw))
      return null;

    var code = raw.Trim().ToUpperInvariant();
    if (code.Length != 2 || !char.IsAsciiLetter(code[0]) || !char.IsAsciiLetter(code[1]))
      return null;

    if (code is "XX" or "T1" or "ZZ")
      return null;

    return code;
  }

  private static SocketsHttpHandler CreateDefaultHandler()
  {
    return new SocketsHttpHandler
    {
      PooledConnectionLifetime = TimeSpan.Zero,
      PooledConnectionIdleTimeout = TimeSpan.Zero,
      ConnectTimeout = ConnectivityTimeout,
      UseProxy = true,
      AllowAutoRedirect = true,
    };
  }

  public void Dispose()
  {
    if (_ownsHttpClient)
      _http.Dispose();
  }

  internal enum IpPayloadFormat
  {
    Json,
    CloudflareTrace,
  }
}
