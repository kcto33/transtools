using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupVoiceHotkeyTests
{
  [Fact]
  public async Task HeldShortcutSignalsSendWhenReleased()
  {
    var held = 1;
    using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    var release = HotkeyService.WaitForReleaseAsync(() => Volatile.Read(ref held) == 1, timeLimit.Token);

    Assert.False(release.IsCompleted);
    Volatile.Write(ref held, 0);

    Assert.True(await release);
  }

  [Fact]
  public async Task CancelingTheVoiceSessionDoesNotSignalSend()
  {
    using var lifetime = new CancellationTokenSource();
    var release = HotkeyService.WaitForReleaseAsync(() => true, lifetime.Token);

    lifetime.Cancel();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release.WaitAsync(TimeSpan.FromSeconds(3)));
  }
}
