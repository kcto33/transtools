namespace ScreenTranslator.Services;

/// <summary>
/// Coalesces post-close managed/unmanaged memory reclamation after UI activity settles,
/// without aggressively purging the entire process working set (which causes page-fault stutter).
/// </summary>
internal static class MemoryReclaimService
{
  private const int DefaultDelayMs = 2500;

  private static readonly object SyncRoot = new();
  private static System.Threading.Timer? _timer;
  private static int _reclaiming;

  internal static void ScheduleReclaim(int delayMs = DefaultDelayMs)
  {
    var safeDelay = Math.Max(150, delayMs);
    lock (SyncRoot)
    {
      _timer ??= new System.Threading.Timer(OnTimerFired, null, Timeout.Infinite, Timeout.Infinite);
      _timer.Change(safeDelay, Timeout.Infinite);
    }
  }

  internal static void ReclaimNow()
  {
    if (Interlocked.Exchange(ref _reclaiming, 1) != 0)
      return;

    try
    {
      // Non-compacting / background-friendly Gen2 + finalizer drain releases InteropBitmap
      // file-mapping sections without evicting WPF/D3D code pages from working set.
      GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
      GC.WaitForPendingFinalizers();
      GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
    }
    finally
    {
      Volatile.Write(ref _reclaiming, 0);
    }
  }

  private static void OnTimerFired(object? state)
  {
    ReclaimNow();
  }
}
