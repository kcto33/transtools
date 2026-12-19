using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class ProxyStatusTests
{
  [Theory]
  [InlineData(0, 0)]
  [InlineData(-5, 0)]
  [InlineData(5, 10)]
  [InlineData(60, 60)]
  [InlineData(999, 600)]
  public void ProxyStatusSettings_NormalizeRefreshInterval_ClampsProperly(int input, int expected)
  {
    Assert.Equal(expected, ProxyStatusSettings.NormalizeRefreshIntervalSeconds(input));
  }

  [Fact]
  public void ProxyStatusSettings_ParseExpectedCountries_HandlesDelimitersAndDeduplicates()
  {
    var parsed = ProxyStatusSettings.ParseExpectedCountries(" jp, us，HK;jp invalid 12 sg ");
    Assert.Equal(["JP", "US", "HK", "SG"], parsed);
    Assert.Equal("JP, US, HK, SG", ProxyStatusSettings.NormalizeExpectedCountries(" jp, us，HK;jp sg "));
  }

  [Fact]
  public async Task ProbeAsync_HealthyOverseasExit_ReturnsHealthyWithCountryAndIp()
  {
    using var handler = new StubHttpMessageHandler(req =>
    {
      if (req.RequestUri!.Host.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
        return new HttpResponseMessage(HttpStatusCode.NoContent);

      if (req.RequestUri.Host.Contains("ip.sb", StringComparison.OrdinalIgnoreCase))
        return JsonResponse("""{"ip":"203.0.113.10","country_code":"JP"}""");

      return new HttpResponseMessage(HttpStatusCode.NotFound);
    });
    using var probe = new ProxyStatusProbeService(handler);

    var snapshot = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);

    Assert.Equal(ProxyStatusKind.Healthy, snapshot.Kind);
    Assert.Equal(ProxyStatusReason.Healthy, snapshot.Reason);
    Assert.Equal("JP", snapshot.CountryCode);
    Assert.Equal("203.0.113.10", snapshot.IpAddress);
    Assert.NotNull(snapshot.LatencyMs);
  }

  [Fact]
  public async Task ProbeAsync_ClashCrashedDirectCn_ReturnsWarningDirectConnection()
  {
    using var handler = new StubHttpMessageHandler(req =>
    {
      if (req.RequestUri!.Host.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
        throw new HttpRequestException("Connection timed out");

      if (req.RequestUri.Host.Contains("ip.sb", StringComparison.OrdinalIgnoreCase))
        return JsonResponse("""{"ip":"114.114.114.114","country_code":"CN"}""");

      return new HttpResponseMessage(HttpStatusCode.NotFound);
    });
    using var probe = new ProxyStatusProbeService(handler);

    var snapshot = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);

    Assert.Equal(ProxyStatusKind.Warning, snapshot.Kind);
    Assert.Equal(ProxyStatusReason.DirectConnection, snapshot.Reason);
    Assert.Equal("CN", snapshot.CountryCode);
    Assert.Equal("114.114.114.114", snapshot.IpAddress);
    Assert.Null(snapshot.LatencyMs);
  }

  [Fact]
  public async Task ProbeAsync_DeadNodeUnreachable_ReturnsErrorUnreachable()
  {
    using var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("Network unreachable"));
    using var probe = new ProxyStatusProbeService(handler);

    var snapshot = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);

    Assert.Equal(ProxyStatusKind.Error, snapshot.Kind);
    Assert.Equal(ProxyStatusReason.Unreachable, snapshot.Reason);
    Assert.Null(snapshot.CountryCode);
    Assert.Null(snapshot.IpAddress);
  }

  [Fact]
  public async Task ProbeAsync_OverseasReachableButIpRuleDirectCn_ReturnsWarningDirectIpRule()
  {
    using var handler = new StubHttpMessageHandler(req =>
    {
      if (req.RequestUri!.Host.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
        return new HttpResponseMessage(HttpStatusCode.NoContent);

      if (req.RequestUri.Host.Contains("ip.sb", StringComparison.OrdinalIgnoreCase))
        return JsonResponse("""{"ip":"223.5.5.5","country_code":"CN"}""");

      return new HttpResponseMessage(HttpStatusCode.NotFound);
    });
    using var probe = new ProxyStatusProbeService(handler);

    var snapshot = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);

    Assert.Equal(ProxyStatusKind.Warning, snapshot.Kind);
    Assert.Equal(ProxyStatusReason.DirectIpRule, snapshot.Reason);
    Assert.Equal("CN", snapshot.CountryCode);
  }

  [Fact]
  public async Task ProbeAsync_ExpectedRegionMismatchAndMatch_ClassifiesProperly()
  {
    using var handler = new StubHttpMessageHandler(req =>
    {
      if (req.RequestUri!.Host.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
        return new HttpResponseMessage(HttpStatusCode.NoContent);

      if (req.RequestUri.Host.Contains("ip.sb", StringComparison.OrdinalIgnoreCase))
        return JsonResponse("""{"ip":"198.51.100.7","country_code":"SG"}""");

      return new HttpResponseMessage(HttpStatusCode.NotFound);
    });
    using var probe = new ProxyStatusProbeService(handler);

    var mismatch = await probe.ProbeAsync(new ProxyStatusSettings { ExpectedCountries = "JP, US" }, CancellationToken.None);
    Assert.Equal(ProxyStatusKind.Warning, mismatch.Kind);
    Assert.Equal(ProxyStatusReason.RegionMismatch, mismatch.Reason);
    Assert.Equal("SG", mismatch.CountryCode);

    var matched = await probe.ProbeAsync(new ProxyStatusSettings { ExpectedCountries = "JP, sg" }, CancellationToken.None);
    Assert.Equal(ProxyStatusKind.Healthy, matched.Kind);
    Assert.Equal(ProxyStatusReason.Healthy, matched.Reason);
  }

  [Fact]
  public async Task ProbeAsync_PrimaryIpEndpointsRateLimited_FallsBackToCloudflareTrace()
  {
    using var handler = new StubHttpMessageHandler(req =>
    {
      var host = req.RequestUri!.Host;
      if (host.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
        return new HttpResponseMessage(HttpStatusCode.NoContent);

      if (host.Contains("cloudflare.com", StringComparison.OrdinalIgnoreCase))
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
          Content = new StringContent("fl=123\nh=www.cloudflare.com\nip=198.51.100.42\nloc=US\n", Encoding.UTF8, "text/plain"),
        };

      return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
    });
    using var probe = new ProxyStatusProbeService(handler);

    var snapshot = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);

    Assert.Equal(ProxyStatusKind.Healthy, snapshot.Kind);
    Assert.Equal("US", snapshot.CountryCode);
    Assert.Equal("198.51.100.42", snapshot.IpAddress);
  }

  [Fact]
  public async Task ProbeAsync_RemembersLastWorkingIpEndpoint_SkipsFailedPrimaryOnNextProbe()
  {
    var requestedHosts = new List<string>();
    using var handler = new StubHttpMessageHandler(req =>
    {
      var host = req.RequestUri!.Host;
      if (host.Contains("gstatic.com", StringComparison.OrdinalIgnoreCase))
        return new HttpResponseMessage(HttpStatusCode.NoContent);

      requestedHosts.Add(host);
      if (host.Contains("geojs.io", StringComparison.OrdinalIgnoreCase))
        return JsonResponse("""{"ip":"203.0.113.55","country_code":"JP"}""");

      return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
    });
    using var probe = new ProxyStatusProbeService(handler);

    var first = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);
    Assert.Equal("JP", first.CountryCode);
    Assert.Equal(2, requestedHosts.Count);

    requestedHosts.Clear();
    var second = await probe.ProbeAsync(new ProxyStatusSettings(), CancellationToken.None);
    Assert.Equal("JP", second.CountryCode);
    Assert.Single(requestedHosts);
    Assert.Contains("geojs.io", requestedHosts[0], StringComparison.OrdinalIgnoreCase);
  }

  [Theory]
  [InlineData(60, ProxyStatusKind.Healthy, 60)]
  [InlineData(300, ProxyStatusKind.Healthy, 300)]
  [InlineData(60, ProxyStatusKind.Error, 15)]
  [InlineData(300, ProxyStatusKind.Warning, 15)]
  [InlineData(10, ProxyStatusKind.Error, 10)]
  public void ComputeNextRefreshDelay_ShortensOnlyWhenUnhealthy(int configuredSeconds, ProxyStatusKind kind, int expectedSeconds)
  {
    Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ProxyStatusTrayService.ComputeNextRefreshDelay(configuredSeconds, kind));
  }

  [Fact]
  public void ComputeNextRefreshDelay_ManualModeStaysInfinite()
  {
    Assert.Equal(Timeout.InfiniteTimeSpan, ProxyStatusTrayService.ComputeNextRefreshDelay(0, ProxyStatusKind.Error));
    Assert.Equal(Timeout.InfiniteTimeSpan, ProxyStatusTrayService.ComputeNextRefreshDelay(0, ProxyStatusKind.Healthy));
  }

  [Fact]
  public void FormatTooltip_LongIpv6Address_NeverExceedsNotifyIconMaxLength()
  {
    var snapshot = new ProxyStatusSnapshot(
      ProxyStatusKind.Healthy,
      ProxyStatusReason.Healthy,
      "JP",
      "2001:0db8:85a3:0000:0000:8a2e:0370:7334",
      245,
      DateTimeOffset.Now);

    var tooltip = ProxyStatusProbeService.FormatTooltip(snapshot);

    Assert.True(tooltip.Length <= ProxyStatusProbeService.MaxNotifyIconTextLength, $"Tooltip length was {tooltip.Length}: {tooltip}");
    Assert.Contains("JP", tooltip);
  }

  [Theory]
  [InlineData("JP", ProxyStatusKind.Healthy)]
  [InlineData("US", ProxyStatusKind.Healthy)]
  [InlineData("HK", ProxyStatusKind.Healthy)]
  [InlineData("TW", ProxyStatusKind.Healthy)]
  [InlineData("SG", ProxyStatusKind.Healthy)]
  [InlineData("KR", ProxyStatusKind.Healthy)]
  [InlineData("GB", ProxyStatusKind.Healthy)]
  [InlineData("DE", ProxyStatusKind.Healthy)]
  [InlineData("CA", ProxyStatusKind.Healthy)]
  [InlineData("AU", ProxyStatusKind.Healthy)]
  [InlineData("CN", ProxyStatusKind.Warning)]
  [InlineData("EE", ProxyStatusKind.Healthy)]
  [InlineData(null, ProxyStatusKind.Checking)]
  [InlineData(null, ProxyStatusKind.Error)]
  [InlineData(null, ProxyStatusKind.Healthy)]
  public void CountryFlagIconRenderer_RendersValidIconWithoutLeaks(string? countryCode, ProxyStatusKind kind)
  {
    var reason = kind switch
    {
      ProxyStatusKind.Checking => ProxyStatusReason.Checking,
      ProxyStatusKind.Healthy => countryCode is null ? ProxyStatusReason.HealthyNoIp : ProxyStatusReason.Healthy,
      ProxyStatusKind.Warning => ProxyStatusReason.DirectConnection,
      _ => ProxyStatusReason.Unreachable,
    };

    var snapshot = new ProxyStatusSnapshot(kind, reason, countryCode, "1.2.3.4", 42, DateTimeOffset.Now);

    using var bitmap = CountryFlagIconRenderer.RenderBitmap(snapshot);
    Assert.Equal(32, bitmap.Width);
    Assert.Equal(32, bitmap.Height);

    var hasVisiblePixel = false;
    for (var y = 0; y < bitmap.Height && !hasVisiblePixel; y++)
    {
      for (var x = 0; x < bitmap.Width; x++)
      {
        if (bitmap.GetPixel(x, y).A > 0)
        {
          hasVisiblePixel = true;
          break;
        }
      }
    }
    Assert.True(hasVisiblePixel);

    using var icon = CountryFlagIconRenderer.Render(snapshot, size: 32);
    Assert.NotNull(icon);
    Assert.Equal(32, icon.Width);
    Assert.Equal(32, icon.Height);
  }

  [Theory]
  [InlineData(16)]
  [InlineData(20)]
  [InlineData(24)]
  [InlineData(32)]
  public void CountryFlagIconRenderer_RendersExactTargetDpiSize(int targetSize)
  {
    var snapshot = new ProxyStatusSnapshot(ProxyStatusKind.Healthy, ProxyStatusReason.Healthy, "KR", "52.231.66.159", 120, DateTimeOffset.Now);
    using var icon = CountryFlagIconRenderer.Render(snapshot, targetSize);
    Assert.Equal(targetSize, icon.Width);
    Assert.Equal(targetSize, icon.Height);
  }

  [Fact]
  public void SettingsService_PersistsProxyStatusSettings()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"transtools-proxy-test-{Guid.NewGuid():N}");
    var settingsPath = Path.Combine(tempDir, "settings.json");
    try
    {
      var service = new SettingsService(settingsPath);
      service.Load();
      service.Settings.ProxyStatus.Enabled = false;
      service.Settings.ProxyStatus.RefreshIntervalSeconds = 30;
      service.Settings.ProxyStatus.RefreshOnNetworkChange = false;
      service.Settings.ProxyStatus.ExpectedCountries = "JP, US";
      service.Save();

      var reloaded = new SettingsService(settingsPath);
      reloaded.Load();
      Assert.False(reloaded.Settings.ProxyStatus.Enabled);
      Assert.Equal(30, reloaded.Settings.ProxyStatus.RefreshIntervalSeconds);
      Assert.False(reloaded.Settings.ProxyStatus.RefreshOnNetworkChange);
      Assert.Equal("JP, US", reloaded.Settings.ProxyStatus.ExpectedCountries);
    }
    finally
    {
      if (Directory.Exists(tempDir))
        Directory.Delete(tempDir, recursive: true);
    }
  }

  [Theory]
  [InlineData("Strings.en.xaml")]
  [InlineData("Strings.zh-CN.xaml")]
  public void ResourceFile_ContainsProxyTrayLocalizationKeys(string fileName)
  {
    var resourcePath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ScreenTranslator", "Resources", fileName);
    var content = File.ReadAllText(resourcePath);

    Assert.Contains("x:Key=\"ProxyTray_Status_Healthy\"", content);
    Assert.Contains("x:Key=\"ProxyTray_Status_Direct\"", content);
    Assert.Contains("x:Key=\"ProxyTray_Status_Unreachable\"", content);
    Assert.Contains("x:Key=\"ProxyTray_RefreshNow\"", content);
    Assert.Contains("x:Key=\"Settings_Section_ProxyStatus\"", content);
    Assert.Contains("x:Key=\"Settings_ProxyStatus_Enable\"", content);
    Assert.Contains("x:Key=\"Settings_ProxyStatus_RefreshInterval\"", content);
  }

  private static HttpResponseMessage JsonResponse(string json) =>
    new(HttpStatusCode.OK)
    {
      Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

  private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      return Task.FromResult(responder(request));
    }
  }
}
