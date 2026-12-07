using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace ScreenTranslator.Services;

internal sealed record LookupRate(decimal Rate, DateOnly Date, LookupSource Source);

internal sealed class LookupExchangeRates(HttpClient client)
{
  private readonly ConcurrentDictionary<(string From, string To), (LookupRate Rate, DateTimeOffset Fetched)> _cache = new();

  internal async Task<LookupRate?> GetAsync(string from, string to, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (!LookupCurrency.IsCode(from) || !LookupCurrency.IsCode(to))
      return null;

    var key = (from, to);
    if (_cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.Fetched < TimeSpan.FromMinutes(20))
      return cached.Rate;

    var isBolivianOfficialPair = key is ("BOB", "USD") or ("USD", "BOB");
    var route = isBolivianOfficialPair ? "providers/bcbo/rate" : "rate";
    var url = new Uri($"https://api.frankfurter.dev/v2/{route}/{from}/{to}");
    var title = isBolivianOfficialPair ? "Banco Central de Bolivia (Frankfurter)" : "Frankfurter";

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(6));
    try
    {
      using var response = await client.GetAsync(url, timeout.Token).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
        return null;

      await using var data = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
      using var json = await JsonDocument.ParseAsync(data, cancellationToken: timeout.Token).ConfigureAwait(false);
      var root = json.RootElement;
      if (!root.TryGetProperty("base", out var baseCode) || baseCode.GetString() != from ||
          !root.TryGetProperty("quote", out var quoteCode) || quoteCode.GetString() != to ||
          !root.TryGetProperty("date", out var dateText) ||
          !DateOnly.TryParseExact(dateText.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
          !root.TryGetProperty("rate", out var value) || !value.TryGetDecimal(out var rate) || rate is <= 0 or > 1_000_000_000_000m)
        return null;

      var result = new LookupRate(rate, date, new LookupSource(title, url));
      if (_cache.Count >= 64)
        _cache.Clear();
      _cache[key] = (result, DateTimeOffset.UtcNow);
      return result;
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
}
