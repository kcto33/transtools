using System.IO;
using System.Text.Json;

namespace ScreenTranslator.Services;

internal enum LookupInputKind
{
  SelectedText,
  SingleScreenshot,
  MultiRegion,
}

internal sealed record LookupLatencyRecord(
  LookupInputKind Kind,
  long FirstConclusionMs,
  long TotalMs,
  DateTimeOffset TimestampUtc)
{
  public bool MetTwoSecondTarget => FirstConclusionMs <= 2000;
}

internal sealed record LookupLatencySummary(
  LookupInputKind Kind,
  int Count,
  int WithinTwoSecondsCount,
  double AverageMs,
  long LastMs)
{
  public double PassRatePercent => Count == 0 ? 0 : Math.Round(WithinTwoSecondsCount * 100.0 / Count, 1);
}

/// <summary>
/// Tracks first-conclusion latency and 2-second pass rates by input mode
/// without persisting any query text, image, or answer content.
/// </summary>
internal sealed class LookupLatencyTracker
{
  private const int MaxStoredRecords = 300;
  private const string FileName = "lookup_latency_metrics.json";

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
  };

  private readonly object _sync = new();
  private readonly string _metricsPath;
  private readonly List<LookupLatencyRecord> _records = [];

  internal LookupLatencyTracker(string? metricsPath = null)
  {
    var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    _metricsPath = string.IsNullOrWhiteSpace(metricsPath)
      ? Path.Combine(appData, "transtools", FileName)
      : metricsPath;
    Load();
  }

  internal static LookupLatencyTracker ForSettingsPath(string? settingsPath)
  {
    var dir = string.IsNullOrWhiteSpace(settingsPath)
      ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "transtools")
      : Path.GetDirectoryName(settingsPath) ?? Environment.CurrentDirectory;
    return new LookupLatencyTracker(Path.Combine(dir, FileName));
  }

  internal void Load()
  {
    lock (_sync)
    {
      try
      {
        if (!File.Exists(_metricsPath))
          return;

        var json = File.ReadAllText(_metricsPath);
        var loaded = JsonSerializer.Deserialize<List<LookupLatencyRecord>>(json, JsonOptions);
        _records.Clear();
        if (loaded is not null)
          _records.AddRange(loaded.TakeLast(MaxStoredRecords));
      }
      catch
      {
        _records.Clear();
      }
    }
  }

  internal void Record(LookupInputKind kind, long firstConclusionMs, long totalMs)
  {
    var safeFirst = Math.Max(0, firstConclusionMs);
    var safeTotal = Math.Max(safeFirst, totalMs);
    var record = new LookupLatencyRecord(kind, safeFirst, safeTotal, DateTimeOffset.UtcNow);

    lock (_sync)
    {
      _records.Add(record);
      if (_records.Count > MaxStoredRecords)
        _records.RemoveRange(0, _records.Count - MaxStoredRecords);
      SaveLocked();
    }
  }

  internal IReadOnlyList<LookupLatencySummary> GetSummaries()
  {
    lock (_sync)
    {
      var kinds = new[]
      {
        LookupInputKind.SelectedText,
        LookupInputKind.SingleScreenshot,
        LookupInputKind.MultiRegion,
      };

      var summaries = new List<LookupLatencySummary>(kinds.Length);
      foreach (var kind in kinds)
      {
        var bucket = _records.Where(r => r.Kind == kind).ToList();
        if (bucket.Count == 0)
        {
          summaries.Add(new LookupLatencySummary(kind, 0, 0, 0, 0));
          continue;
        }

        summaries.Add(new LookupLatencySummary(
          kind,
          bucket.Count,
          bucket.Count(r => r.MetTwoSecondTarget),
          Math.Round(bucket.Average(r => r.FirstConclusionMs), 0),
          bucket[^1].FirstConclusionMs));
      }

      return summaries;
    }
  }

  internal void Clear()
  {
    lock (_sync)
    {
      _records.Clear();
      SaveLocked();
    }
  }

  /// <summary>
  /// Returns true only once a meaningful conclusion (not placeholder or stray fragment) has appeared.
  /// </summary>
  internal static bool IsMeaningfulConclusion(string? summary, bool isFinal)
  {
    var trimmed = summary?.Trim() ?? string.Empty;
    if (trimmed.Length == 0 || trimmed is "..." or "…")
      return false;

    if (isFinal)
      return trimmed.Length >= 2;

    if (trimmed.Length >= 3 && (trimmed.Contains('／') || trimmed.Contains('/')))
      return true;

    if (trimmed.Length >= 6 &&
        (trimmed.EndsWith('。') || trimmed.EndsWith('！') || trimmed.EndsWith('？') ||
         trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?') ||
         trimmed.Contains('≈')))
    {
      return true;
    }

    return trimmed.Length >= 16;
  }

  private void SaveLocked()
  {
    try
    {
      var dir = Path.GetDirectoryName(_metricsPath);
      if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
        Directory.CreateDirectory(dir);

      var json = JsonSerializer.Serialize(_records, JsonOptions);
      File.WriteAllText(_metricsPath, json);
    }
    catch
    {
      // Best-effort metrics persistence.
    }
  }
}
