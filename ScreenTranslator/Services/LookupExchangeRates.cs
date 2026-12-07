using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace ScreenTranslator.Services;

internal sealed record LookupRate(decimal Rate, DateOnly Date, LookupSource Source);

internal sealed class LookupExchangeRates
{
  private const string CacheFileName = "lookup_exchange_rates_cache.json";
  private static readonly Uri FallbackInfoUrl = new("https://www.exchangerate-api.com");

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
  };

  private readonly HttpClient _client;
  private readonly string? _cachePath;
  private readonly Func<DateOnly> _todayProvider;
  private readonly object _diskSync = new();
  private readonly ConcurrentDictionary<(string From, string To), (LookupRate Rate, DateOnly FetchedDate, DateTimeOffset Fetched)> _cache = new();

  internal LookupExchangeRates(
    HttpClient client,
    string? cachePath = null,
    Func<DateOnly>? todayProvider = null)
  {
    _client = client;
    _cachePath = string.IsNullOrWhiteSpace(cachePath) ? null : cachePath;
    _todayProvider = todayProvider ?? (() => DateOnly.FromDateTime(DateTime.Now));
    LoadDiskCache();
  }

  internal static string GetDefaultCachePath(string? settingsPath)
  {
    var dir = string.IsNullOrWhiteSpace(settingsPath)
      ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "transtools")
      : Path.GetDirectoryName(settingsPath) ?? Environment.CurrentDirectory;
    return Path.Combine(dir, CacheFileName);
  }

  internal async Task<LookupRate?> GetAsync(string from, string to, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (!LookupCurrency.IsCode(from) || !LookupCurrency.IsCode(to))
      return null;

    var today = _todayProvider();
    var key = (from, to);
    if (_cache.TryGetValue(key, out var cached) &&
        (cached.FetchedDate == today || DateTimeOffset.UtcNow - cached.Fetched < TimeSpan.FromMinutes(20)))
    {
      return cached.Rate;
    }

    var primary = await TryFetchFrankfurterAsync(from, to, ct).ConfigureAwait(false);
    if (primary.Rate is not null)
    {
      StoreRate(key, primary.Rate, today);
      return primary.Rate;
    }

    if (primary.UnsupportedPair)
    {
      var fallback = await TryFetchOpenErApiAsync(from, to, today, ct).ConfigureAwait(false);
      if (fallback is not null)
      {
        StoreRate(key, fallback, today);
        return fallback;
      }
    }

    return null;
  }

  private async Task<(LookupRate? Rate, bool UnsupportedPair)> TryFetchFrankfurterAsync(string from, string to, CancellationToken ct)
  {
    var isBolivianOfficialPair = (from, to) is ("BOB", "USD") or ("USD", "BOB");
    var route = isBolivianOfficialPair ? "providers/bcbo/rate" : "rate";
    var url = new Uri($"https://api.frankfurter.dev/v2/{route}/{from}/{to}");
    var title = isBolivianOfficialPair ? "Banco Central de Bolivia (Frankfurter)" : "Frankfurter";

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(6));
    try
    {
      using var response = await _client.GetAsync(url, timeout.Token).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        var unsupported = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity;
        return (null, unsupported);
      }

      await using var data = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
      using var json = await JsonDocument.ParseAsync(data, cancellationToken: timeout.Token).ConfigureAwait(false);
      var root = json.RootElement;
      if (!root.TryGetProperty("base", out var baseCode) || baseCode.GetString() != from ||
          !root.TryGetProperty("quote", out var quoteCode) || quoteCode.GetString() != to ||
          !root.TryGetProperty("date", out var dateText) ||
          !DateOnly.TryParseExact(dateText.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
          !root.TryGetProperty("rate", out var value) || !value.TryGetDecimal(out var rate) || rate is <= 0 or > 1_000_000_000_000m)
        return (null, false);

      return (new LookupRate(rate, date, new LookupSource(title, url)), false);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return (null, false);
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException)
    {
      return (null, false);
    }
  }

  private async Task<LookupRate?> TryFetchOpenErApiAsync(string from, string to, DateOnly today, CancellationToken ct)
  {
    var url = new Uri($"https://open.er-api.com/v6/latest/{from}");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(6));
    try
    {
      using var response = await _client.GetAsync(url, timeout.Token).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
        return null;

      await using var data = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
      using var json = await JsonDocument.ParseAsync(data, cancellationToken: timeout.Token).ConfigureAwait(false);
      var root = json.RootElement;
      if (!root.TryGetProperty("rates", out var ratesElem) || ratesElem.ValueKind != JsonValueKind.Object)
        return null;

      if (!ratesElem.TryGetProperty(to, out var rateElem) || !rateElem.TryGetDecimal(out var rate) ||
          rate is <= 0 or > 1_000_000_000_000m)
        return null;

      var quoteDate = today;
      if (root.TryGetProperty("time_last_update_utc", out var utcElem) &&
          utcElem.ValueKind == JsonValueKind.String &&
          DateTimeOffset.TryParse(utcElem.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
      {
        quoteDate = DateOnly.FromDateTime(dto.UtcDateTime);
      }

      return new LookupRate(rate, quoteDate, new LookupSource("ExchangeRate-API", FallbackInfoUrl));
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      return null;
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException)
    {
      return null;
    }
  }

  private void StoreRate((string From, string To) key, LookupRate rate, DateOnly today)
  {
    if (_cache.Count >= 128)
      _cache.Clear();
    _cache[key] = (rate, today, DateTimeOffset.UtcNow);
    SaveDiskCache();
  }

  private void LoadDiskCache()
  {
    if (_cachePath is null)
      return;

    lock (_diskSync)
    {
      try
      {
        if (!File.Exists(_cachePath))
          return;

        var json = File.ReadAllText(_cachePath);
        var entries = JsonSerializer.Deserialize<List<DiskCacheEntry>>(json, JsonOptions);
        if (entries is null)
          return;

        var today = _todayProvider();
        foreach (var entry in entries)
        {
          if (!LookupCurrency.IsCode(entry.From) || !LookupCurrency.IsCode(entry.To) || entry.Rate <= 0)
            continue;
          if (!DateOnly.TryParseExact(entry.FetchedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fetchedDate) ||
              fetchedDate != today)
            continue;
          if (!DateOnly.TryParseExact(entry.QuoteDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var quoteDate))
            continue;
          if (!Uri.TryCreate(entry.SourceUrl, UriKind.Absolute, out var sourceUri))
            continue;

          var title = string.IsNullOrWhiteSpace(entry.SourceTitle) ? "ExchangeRate" : entry.SourceTitle;
          var rate = new LookupRate(entry.Rate, quoteDate, new LookupSource(title, sourceUri));
          _cache[(entry.From, entry.To)] = (rate, fetchedDate, DateTimeOffset.UtcNow);
        }
      }
      catch
      {
        // Ignore corrupt cache files.
      }
    }
  }

  private void SaveDiskCache()
  {
    if (_cachePath is null)
      return;

    lock (_diskSync)
    {
      try
      {
        var today = _todayProvider();
        var entries = _cache
          .Where(kv => kv.Value.FetchedDate == today)
          .Select(kv => new DiskCacheEntry(
            kv.Key.From,
            kv.Key.To,
            kv.Value.Rate.Rate,
            kv.Value.Rate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            kv.Value.FetchedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            kv.Value.Rate.Source.Title,
            kv.Value.Rate.Source.Url.ToString()))
          .ToList();

        var dir = Path.GetDirectoryName(_cachePath);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
          Directory.CreateDirectory(dir);

        File.WriteAllText(_cachePath, JsonSerializer.Serialize(entries, JsonOptions));
      }
      catch
      {
        // Best-effort cache persistence.
      }
    }
  }

  private sealed record DiskCacheEntry(
    string From,
    string To,
    decimal Rate,
    string QuoteDate,
    string FetchedDate,
    string SourceTitle,
    string SourceUrl);
}
