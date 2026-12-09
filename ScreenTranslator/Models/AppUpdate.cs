namespace ScreenTranslator.Models;

public enum AppUpdatePhase
{
  Idle,
  Checking,
  UpToDate,
  Available,
  Downloading,
  Ready,
  Installing,
}

public sealed record AppRelease(
  Version Version,
  Uri DownloadUri,
  long Size,
  string Sha256,
  string Notes);

public sealed record AppUpdateStatus(
  AppUpdatePhase Phase,
  AppRelease? Release = null,
  long DownloadedBytes = 0,
  string? ErrorKey = null,
  Version? LatestVersion = null,
  string? LatestNotes = null)
{
  public bool IsBusy => Phase is AppUpdatePhase.Checking or AppUpdatePhase.Downloading or AppUpdatePhase.Installing;
  public double Progress => Release is { Size: > 0 } ? Math.Clamp(100d * DownloadedBytes / Release.Size, 0, 100) : 0;
}
