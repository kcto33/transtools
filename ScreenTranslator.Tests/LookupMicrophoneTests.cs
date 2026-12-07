using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupMicrophoneTests
{
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task HoldEndedBeforeRecordingProducesNoAudio(bool send)
  {
    var callbacks = 0;
    var audio = await LookupMicrophone.RecordAsync(Task.FromResult(send), () => callbacks++, () => callbacks++,
      CancellationToken.None);

    Assert.Null(audio);
    Assert.Equal(0, callbacks);
  }

  [Fact]
  public async Task CanceledSessionDoesNotStartRecording()
  {
    var callbacks = 0;
    var release = new TaskCompletionSource<bool>();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LookupMicrophone.RecordAsync(release.Task,
      () => callbacks++, () => callbacks++, new CancellationToken(canceled: true)));

    Assert.Equal(0, callbacks);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task RecordingLimitWaitsForTheExplicitEndOfHold(bool send)
  {
    var limitNotifications = 0;
    var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    var pending = LookupMicrophone.WaitForReleaseAfterLimitAsync(release.Task, () => limitNotifications++,
      CancellationToken.None);

    Assert.Equal(1, limitNotifications);
    Assert.False(pending.IsCompleted);
    release.SetResult(send);
    Assert.Equal(send, await pending);
    Assert.Equal(1, limitNotifications);
  }
}
