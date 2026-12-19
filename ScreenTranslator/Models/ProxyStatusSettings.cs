namespace ScreenTranslator.Models;

public sealed class ProxyStatusSettings
{
  public const int DefaultRefreshIntervalSeconds = 60;
  public const int MinRefreshIntervalSeconds = 10;
  public const int MaxRefreshIntervalSeconds = 600;

  public bool Enabled { get; set; } = true;
  public int RefreshIntervalSeconds { get; set; } = DefaultRefreshIntervalSeconds;
  public bool RefreshOnNetworkChange { get; set; } = true;
  public string ExpectedCountries { get; set; } = string.Empty;

  public static int NormalizeRefreshIntervalSeconds(int seconds)
  {
    if (seconds <= 0)
      return 0;

    return Math.Clamp(seconds, MinRefreshIntervalSeconds, MaxRefreshIntervalSeconds);
  }

  public static IReadOnlyList<string> ParseExpectedCountries(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw))
      return [];

    var parts = raw.Split([',', ';', ' ', '\t', '\r', '\n', '，', '、'], StringSplitOptions.RemoveEmptyEntries);
    var result = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var part in parts)
    {
      var code = part.Trim().ToUpperInvariant();
      if (code.Length == 2 && char.IsAsciiLetter(code[0]) && char.IsAsciiLetter(code[1]) && seen.Add(code))
      {
        result.Add(code);
      }
    }

    return result;
  }

  public static string NormalizeExpectedCountries(string? raw)
  {
    return string.Join(", ", ParseExpectedCountries(raw));
  }

  public ProxyStatusSettings Clone()
  {
    return new ProxyStatusSettings
    {
      Enabled = Enabled,
      RefreshIntervalSeconds = NormalizeRefreshIntervalSeconds(RefreshIntervalSeconds),
      RefreshOnNetworkChange = RefreshOnNetworkChange,
      ExpectedCountries = NormalizeExpectedCountries(ExpectedCountries),
    };
  }
}
