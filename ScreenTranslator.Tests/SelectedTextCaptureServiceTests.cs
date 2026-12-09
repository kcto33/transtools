using System.Runtime.InteropServices;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class SelectedTextCaptureServiceTests
{
  [Theory]
  [InlineData("")]
  [InlineData("   \r\n")]
  public async Task TryCaptureAsync_SkipsCopyAndAllWaiting_WhenAccessibilityConfirmsAnEmptySelection(string selection)
  {
    var platform = new FakePlatform
    {
      SelectedText = selection,
      CaptureClipboardException = new COMException("The clipboard must not be read."),
    };
    var service = new SelectedTextCaptureService(
      platform,
      () => throw new InvalidOperationException("Clipboard capture must not start."),
      (delay, ct) => throw new InvalidOperationException("An empty selection must not wait."));

    Assert.Null(await service.TryCaptureAsync(CancellationToken.None));
    Assert.Equal(0, platform.SendCopyCount);
    Assert.Null(platform.RestoredSnapshot);
  }

  [Fact]
  public async Task TryCaptureAsync_UsesAccessibleSelectionWithoutCopyingOrReadingTheClipboard()
  {
    var platform = new FakePlatform
    {
      SelectedText = "  大语言模型  ",
      CaptureClipboardException = new COMException("The clipboard is busy."),
    };
    var suppressed = false;
    var service = new SelectedTextCaptureService(platform, () => { suppressed = true; return null; });

    Assert.Equal("大语言模型", await service.TryCaptureAsync(CancellationToken.None));
    Assert.Equal(0, platform.SendCopyCount);
    Assert.False(suppressed);
    Assert.Null(platform.RestoredSnapshot);
  }

  [Theory]
  [InlineData("")]
  [InlineData("selected text")]
  public async Task TryCaptureAsync_DoesNotQueueAccessibleResultsBehindAnotherClipboardProbe(string text)
  {
    var pendingSnapshot = new TaskCompletionSource<SelectedTextCaptureService.ClipboardSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    var slowService = new SelectedTextCaptureService(new FakePlatform { PendingSnapshot = pendingSnapshot.Task }, () => null, timeoutMs: 1, pollIntervalMs: 1);
    var slowCapture = slowService.TryCaptureAsync(CancellationToken.None);
    try
    {
      Assert.False(slowCapture.IsCompleted);
      var fastService = new SelectedTextCaptureService(new FakePlatform { SelectedText = text }, () => null);

      var result = fastService.TryCaptureAsync(CancellationToken.None);

      Assert.True(result.IsCompletedSuccessfully);
      Assert.Equal(string.IsNullOrEmpty(text) ? null : text, await result);
    }
    finally
    {
      pendingSnapshot.TrySetResult(new SelectedTextCaptureService.ClipboardSnapshot("original", true));
      await slowCapture;
    }
  }

  [Fact]
  public async Task TryCaptureAsync_ReadsImmediateCopyWithoutAFixedDelay_AndRestoresClipboard()
  {
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", true),
      ClipboardSequenceNumbers = [10, 11],
      ClipboardTexts = [" selected "],
    };
    var delays = new List<TimeSpan>();
    var service = new SelectedTextCaptureService(platform, () => null, (delay, ct) =>
    {
      delays.Add(delay);
      return Task.CompletedTask;
    });

    Assert.Equal("selected", await service.TryCaptureAsync(CancellationToken.None));
    Assert.Empty(delays);
    Assert.Equal(1, platform.SendCopyCount);
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
  }

  [Fact]
  public async Task TryCaptureAsync_FallsBackToCopyWhenTheAccessibilityProviderFails()
  {
    var platform = new FakePlatform
    {
      SelectionException = new InvalidOperationException("No text selection pattern."),
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", true),
      ClipboardSequenceNumbers = [10, 11],
      ClipboardTexts = ["大语言模型"],
    };
    var service = new SelectedTextCaptureService(platform, () => null, settleDelayMs: 0);

    Assert.Equal("大语言模型", await service.TryCaptureAsync(CancellationToken.None));
    Assert.Equal(1, platform.SendCopyCount);
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
  }

  [Fact]
  public async Task TryCaptureAsync_FallsBackWhenAnAccessibilityProviderDoesNotRespond()
  {
    var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var platform = new FakePlatform
    {
      PendingSelection = pending.Task,
      ClipboardSequenceNumbers = [10, 11],
      ClipboardTexts = ["大语言模型"],
    };
    var service = new SelectedTextCaptureService(platform, () => null, settleDelayMs: 0);
    try
    {
      Assert.Equal("大语言模型", await service.TryCaptureAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
      Assert.Equal(1, platform.SendCopyCount);
    }
    finally { pending.TrySetResult(null); }
  }

  [Fact]
  public async Task TryCaptureAsync_CancelsDuringAccessibilityReadWithoutSendingCopy()
  {
    using var cancel = new CancellationTokenSource();
    var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var platform = new FakePlatform { PendingSelection = pending.Task };
    var service = new SelectedTextCaptureService(platform, () => null);
    var capture = service.TryCaptureAsync(cancel.Token);
    cancel.Cancel();
    try
    {
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
      Assert.Equal(0, platform.SendCopyCount);
    }
    finally { pending.TrySetResult(null); }
  }

  [Fact]
  public async Task TryCaptureAsync_KeepsTextPriority_WhenPrefetchCompletesDuringAnEmptyCopyFallback()
  {
    var platform = new FakePlatform();
    platform.SendCopyAction = () => platform.PrefetchedSelection = " late selected text ";
    var service = new SelectedTextCaptureService(platform, () => null, timeoutMs: 1, pollIntervalMs: 1);

    Assert.Equal("late selected text", await service.TryCaptureAsync(CancellationToken.None));
    Assert.Equal(1, platform.SendCopyCount);
  }

  [Fact]
  public async Task TryCaptureAsync_ReturnsTrimmedSelectedText_AndRestoresClipboard()
  {
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceNumbers = [10, 11],
      ClipboardTexts = [null, "  selected text  "],
    };
    var suppression = new TrackingDisposable();
    var service = new SelectedTextCaptureService(
      platform,
      () => suppression,
      timeoutMs: 120,
      settleDelayMs: 0,
      pollIntervalMs: 1);

    var result = await service.TryCaptureAsync(CancellationToken.None);

    Assert.Equal("selected text", result);
    Assert.False(platform.Cleared);
    Assert.Equal(1, platform.SendCopyCount);
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
    Assert.True(suppression.Disposed);
  }

  [Fact]
  public async Task TryCaptureAsync_ReturnsNull_WhenCopyDoesNotProduceTextWithinTimeout()
  {
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceNumbers = [10, 10, 10],
      ClipboardTexts = [null, null, null],
    };
    var service = new SelectedTextCaptureService(
      platform,
      () => null,
      timeoutMs: 3,
      settleDelayMs: 0,
      pollIntervalMs: 1);

    var result = await service.TryCaptureAsync(CancellationToken.None);

    Assert.Null(result);
    Assert.Null(platform.RestoredSnapshot);
  }

  [Fact]
  public async Task TryCaptureAsync_ReturnsWithinBudget_WhenClipboardSnapshotDoesNotRespond()
  {
    var pendingSnapshot = new TaskCompletionSource<SelectedTextCaptureService.ClipboardSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    var platform = new FakePlatform { PendingSnapshot = pendingSnapshot.Task };
    var suppression = new TrackingDisposable();
    var service = new SelectedTextCaptureService(platform, () => suppression, timeoutMs: 20, settleDelayMs: 0);

    try
    {
      var result = await service.TryCaptureAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

      Assert.Null(result);
      Assert.Equal(0, platform.SendCopyCount);
    }
    finally
    {
      pendingSnapshot.SetResult(new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true));
    }

    await suppression.DisposedTask.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal(0, platform.SendCopyCount);
    Assert.Null(platform.RestoredSnapshot);
  }

  [Fact]
  public async Task TryCaptureAsync_ReturnsWithinBudget_WhenClipboardReadDoesNotRespond()
  {
    var pendingText = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceNumbers = [10, 11],
      PendingText = pendingText.Task,
    };
    var suppression = new TrackingDisposable();
    var service = new SelectedTextCaptureService(platform, () => suppression, timeoutMs: 20, settleDelayMs: 0);

    try
    {
      var result = await service.TryCaptureAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

      Assert.Null(result);
    }
    finally
    {
      pendingText.SetResult(null);
    }

    await suppression.DisposedTask.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
    Assert.Equal(11u, platform.RestoredSequence);
  }

  [Fact]
  public async Task TryCaptureAsync_KeepsCapturedText_WhenClipboardRestoreDoesNotRespond()
  {
    var pendingRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceNumbers = [10, 11],
      ClipboardTexts = ["selected"],
      PendingRestore = pendingRestore.Task,
    };
    var suppression = new TrackingDisposable();
    var service = new SelectedTextCaptureService(platform, () => suppression, timeoutMs: 20, settleDelayMs: 0);

    try
    {
      var result = await service.TryCaptureAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

      Assert.Equal("selected", result);
    }
    finally
    {
      pendingRestore.SetResult();
    }

    await suppression.DisposedTask.WaitAsync(TimeSpan.FromSeconds(2));
  }

  [Fact]
  public async Task TryCaptureAsync_PropagatesExternalCancellation()
  {
    using var cts = new CancellationTokenSource();
    var pendingSnapshot = new TaskCompletionSource<SelectedTextCaptureService.ClipboardSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    var platform = new FakePlatform { PendingSnapshot = pendingSnapshot.Task };
    var suppression = new TrackingDisposable();
    var service = new SelectedTextCaptureService(platform, () => suppression);
    var captureTask = service.TryCaptureAsync(cts.Token);

    cts.Cancel();
    try
    {
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => captureTask);
    }
    finally
    {
      pendingSnapshot.SetResult(new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true));
    }

    await suppression.DisposedTask.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal(0, platform.SendCopyCount);
  }

  [Fact]
  public async Task TryCaptureAsync_DefaultBudget_WaitsLongEnoughForSlightlyDelayedClipboardText()
  {
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceNumbers = [10, 10, 10, 10, 10, 10, 11],
      ClipboardTexts = [" delayed text "],
    };
    var service = new SelectedTextCaptureService(
      platform,
      () => null,
      (delay, ct) => Task.CompletedTask);

    var result = await service.TryCaptureAsync(CancellationToken.None);

    Assert.Equal("delayed text", result);
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
  }

  [Fact]
  public async Task TryCaptureAsync_DefaultBudget_AllowsModeratelyDelayedClipboardText()
  {
    var elapsedMs = 0.0;
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceProvider = () => elapsedMs >= 300 ? 11u : 10u,
      ClipboardTexts = [" slower text "],
    };
    var service = new SelectedTextCaptureService(
      platform,
      () => null,
      (delay, ct) =>
      {
        elapsedMs += delay.TotalMilliseconds;
        return Task.CompletedTask;
      });

    var result = await service.TryCaptureAsync(CancellationToken.None);

    Assert.Equal("slower text", result);
    Assert.Equal(300, elapsedMs);
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
  }

  [Fact]
  public async Task TryCaptureAsync_IgnoresExistingClipboardText_UntilClipboardChanges()
  {
    var platform = new FakePlatform
    {
      Snapshot = new SelectedTextCaptureService.ClipboardSnapshot("original", hasData: true),
      ClipboardSequenceNumbers = [10, 10, 10, 11],
      ClipboardTexts = [" selected after copy "],
    };
    var service = new SelectedTextCaptureService(
      platform,
      () => null,
      timeoutMs: 120,
      settleDelayMs: 0,
      pollIntervalMs: 1);

    var result = await service.TryCaptureAsync(CancellationToken.None);

    Assert.Equal("selected after copy", result);
    Assert.False(platform.Cleared);
    Assert.Equal("original", platform.RestoredSnapshot?.Text);
  }

  [Fact]
  public async Task TryCaptureAsync_ContinuesWhenClipboardSnapshotContainsInvalidData()
  {
    var platform = new FakePlatform
    {
      CaptureClipboardException = new COMException("bad clipboard data", unchecked((int)0x800401D3)),
      ClipboardSequenceNumbers = [10, 11],
      ClipboardTexts = [" selected despite bad snapshot "],
    };
    var service = new SelectedTextCaptureService(
      platform,
      () => null,
      timeoutMs: 120,
      settleDelayMs: 0,
      pollIntervalMs: 1);

    var result = await service.TryCaptureAsync(CancellationToken.None);

    Assert.Equal("selected despite bad snapshot", result);
    Assert.Equal(1, platform.SendCopyCount);
    Assert.Null(platform.RestoredSnapshot);
  }

  private sealed class FakePlatform : SelectedTextCaptureService.IPlatform
  {
    private int _readIndex;
    private int _sequenceIndex;

    public SelectedTextCaptureService.ClipboardSnapshot Snapshot { get; set; } = new(null, false);
    public Exception? CaptureClipboardException { get; set; }
    public Task<SelectedTextCaptureService.ClipboardSnapshot>? PendingSnapshot { get; set; }
    public Task<string?>? PendingText { get; set; }
    public Task? PendingRestore { get; set; }
    public string? SelectedText { get; set; }
    public Task<string?>? PendingSelection { get; set; }
    public Exception? SelectionException { get; set; }
    public string? PrefetchedSelection { get; set; }
    public Action? SendCopyAction { get; set; }
    public List<uint> ClipboardSequenceNumbers { get; set; } = [];
    public Func<uint>? ClipboardSequenceProvider { get; set; }
    public List<string?> ClipboardTexts { get; set; } = [];
    public bool Cleared { get; private set; }
    public int SendCopyCount { get; private set; }
    public SelectedTextCaptureService.ClipboardSnapshot? RestoredSnapshot { get; private set; }
    public uint? RestoredSequence { get; private set; }

    public bool CanCapture() => true;

    public Task<string?> ReadSelectedTextAsync(CancellationToken ct) => SelectionException is null
      ? PendingSelection ?? Task.FromResult(SelectedText)
      : Task.FromException<string?>(SelectionException);

    public bool TryGetPrefetchedSelection(out string? text)
    {
      text = PrefetchedSelection;
      return text is not null;
    }

    public Task<SelectedTextCaptureService.ClipboardSnapshot> CaptureClipboardAsync(CancellationToken ct)
    {
      if (CaptureClipboardException is not null)
        return Task.FromException<SelectedTextCaptureService.ClipboardSnapshot>(CaptureClipboardException);

      return PendingSnapshot ?? Task.FromResult(Snapshot);
    }

    public Task ClearClipboardAsync(CancellationToken ct)
    {
      Cleared = true;
      return Task.CompletedTask;
    }

    public uint GetClipboardSequenceNumber()
    {
      if (ClipboardSequenceProvider is not null)
        return ClipboardSequenceProvider();

      if (ClipboardSequenceNumbers.Count == 0)
        return 0;

      var index = Math.Min(_sequenceIndex, ClipboardSequenceNumbers.Count - 1);
      var value = ClipboardSequenceNumbers[index];
      if (_sequenceIndex < ClipboardSequenceNumbers.Count - 1)
        _sequenceIndex++;
      return value;
    }

    public Task<string?> ReadClipboardTextAsync(CancellationToken ct)
    {
      if (PendingText is not null)
        return PendingText;

      if (_readIndex >= ClipboardTexts.Count)
        return Task.FromResult<string?>(null);

      return Task.FromResult(ClipboardTexts[_readIndex++]);
    }

    public Task RestoreClipboardAsync(SelectedTextCaptureService.ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken ct)
    {
      RestoredSnapshot = snapshot;
      RestoredSequence = expectedSequence;
      return PendingRestore ?? Task.CompletedTask;
    }

    public Task SendCopyAsync(CancellationToken ct)
    {
      SendCopyCount++;
      SendCopyAction?.Invoke();
      return Task.CompletedTask;
    }
  }

  private sealed class TrackingDisposable : IDisposable
  {
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Disposed { get; private set; }
    public Task DisposedTask => _disposed.Task;

    public void Dispose()
    {
      Disposed = true;
      _disposed.TrySetResult();
    }
  }
}
