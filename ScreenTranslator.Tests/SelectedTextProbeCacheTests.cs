using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class SelectedTextProbeCacheTests
{
  [Theory]
  [InlineData(0x31u, 2u, false)] // Ctrl+1 is the translation hotkey.
  [InlineData(0x51u, 2u, false)] // Ctrl+Q is the query hotkey.
  [InlineData(0x41u, 2u, true)] // Ctrl+A changes the text selection.
  [InlineData(0x27u, 4u, true)] // Shift+Right changes the text selection.
  [InlineData(0x31u, 0u, true)] // Typing 1 changes the text.
  [InlineData(0x51u, 6u, true)] // A different modifier combination is not the query hotkey.
  [InlineData(0x11u, 2u, false)] // Pressing Ctrl alone preserves the snapshot.
  public void InputInvalidation_PreservesCaptureChords_AndRejectsSelectionChangingKeys(uint key, uint modifiers, bool invalidate)
  {
    Assert.Equal(invalidate, SelectedTextPrefetchService.ShouldInvalidateKey(key, modifiers, [(2, 0x31), (2, 0x51)]));
  }

  [Theory]
  [InlineData("")]
  [InlineData("selected text")]
  public async Task ReadAsync_ReturnsPreloadedEmptyOrSelectedTextImmediately_WithoutAnotherProbe(string text)
  {
    var reads = 0;
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) =>
    {
      reads++;
      return Task.FromResult<string?>(text);
    }, CancellationToken.None);
    await cache.RefreshAsync();

    var result = cache.ReadAsync(new IntPtr(10), CancellationToken.None);

    Assert.True(result.IsCompletedSuccessfully);
    Assert.Equal(text, await result);
    Assert.Equal(1, reads);
  }

  [Theory]
  [InlineData("", "newly selected text")]
  [InlineData("old selection", "")]
  public async Task ReadAsync_RechecksAfterInputInsteadOfReusingAnOldSelectionState(string oldText, string newText)
  {
    var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = 0;
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) =>
      ++reads == 1 ? Task.FromResult<string?>(oldText) : pending.Task, CancellationToken.None);
    await cache.RefreshAsync();
    cache.Invalidate();

    var result = cache.ReadAsync(new IntPtr(10), CancellationToken.None);
    Assert.False(result.IsCompleted);
    pending.SetResult(newText);

    Assert.Equal(newText, await result);
    Assert.Equal(2, reads);
  }

  [Fact]
  public async Task ReadAsync_DoesNotUseAResultFromAnotherWindow()
  {
    var foreground = new IntPtr(10);
    var cache = new SelectedTextProbeCache(() => foreground,
      (window, _) => Task.FromResult<string?>(window == new IntPtr(10) ? "old text" : "new text"), CancellationToken.None);
    await cache.RefreshAsync();
    foreground = new IntPtr(20);

    Assert.Null(await cache.ReadAsync(new IntPtr(10), CancellationToken.None));
    Assert.Equal("new text", await cache.ReadAsync(foreground, CancellationToken.None));
  }

  [Fact]
  public async Task ReadAsync_DiscardsAnExpiredSnapshot()
  {
    long now = 1000;
    var reads = 0;
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) =>
      Task.FromResult<string?>(++reads == 1 ? "" : "new text"), CancellationToken.None, () => now);
    await cache.RefreshAsync();
    now += 501;

    Assert.Equal("new text", await cache.ReadAsync(new IntPtr(10), CancellationToken.None));
    Assert.Equal(2, reads);
  }

  [Fact]
  public async Task ReadAsync_SharesAnInFlightPrefetch_AndCancellingOneCallerKeepsItAvailable()
  {
    var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = 0;
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) =>
    {
      reads++;
      return pending.Task;
    }, CancellationToken.None);
    var refresh = cache.RefreshAsync();
    using var caller = new CancellationTokenSource();
    var cancelledRead = cache.ReadAsync(new IntPtr(10), caller.Token);
    caller.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRead);

    var liveRead = cache.ReadAsync(new IntPtr(10), CancellationToken.None);
    pending.SetResult("selected text");

    Assert.Equal("selected text", await liveRead);
    await refresh;
    Assert.Equal(1, reads);
  }

  [Fact]
  public async Task ReadAsync_LateOldProbeCannotOverwriteTheNewSelection()
  {
    var oldPending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var newPending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = 0;
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) =>
      ++reads == 1 ? oldPending.Task : newPending.Task, CancellationToken.None);
    var oldRefresh = cache.RefreshAsync();
    cache.Invalidate();
    var current = cache.ReadAsync(new IntPtr(10), CancellationToken.None);
    newPending.SetResult("new selection");
    Assert.Equal("new selection", await current);

    oldPending.SetResult("");
    await oldRefresh;

    Assert.Equal("new selection", await cache.ReadAsync(new IntPtr(10), CancellationToken.None));
    Assert.Equal(2, reads);
  }

  [Fact]
  public async Task ReadAsync_DoesNotTreatAnUnavailableProviderAsAnEmptySelection()
  {
    var reads = 0;
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) =>
      Task.FromResult<string?>(++reads == 1 ? null : "selected text"), CancellationToken.None);
    await cache.RefreshAsync();

    Assert.Equal("selected text", await cache.ReadAsync(new IntPtr(10), CancellationToken.None));
    Assert.Equal(2, reads);
  }

  [Fact]
  public async Task ReadAsync_DiscardsAProbeIfTheForegroundChangesWhileItIsReading()
  {
    var foreground = new IntPtr(10);
    var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cache = new SelectedTextProbeCache(() => foreground, (_, _) => pending.Task, CancellationToken.None);
    var result = cache.ReadAsync(foreground, CancellationToken.None);
    foreground = new IntPtr(20);
    pending.SetResult("old window text");

    Assert.Null(await result);
  }

  [Fact]
  public async Task ReadAsync_DoesNotReuseSnapshotsAfterShutdown()
  {
    using var lifetime = new CancellationTokenSource();
    var cache = new SelectedTextProbeCache(() => new IntPtr(10), (_, _) => Task.FromResult<string?>("selected text"), lifetime.Token);
    await cache.RefreshAsync();
    lifetime.Cancel();

    Assert.Null(await cache.ReadAsync(new IntPtr(10), CancellationToken.None));
  }
}
