using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class SelectionFlowControllerTests
{
  [Fact]
  public async Task StartSelectionOrTranslateSelectedTextAsync_UsesSelectedText_WhenCaptureSucceeds()
  {
    var settings = new SettingsService();
    var usedSelectedText = false;
    var startedOverlay = false;
    var controller = new SelectionFlowController(
      settings,
      tryCaptureSelectedTextAsync: _ => Task.FromResult<string?>("selected"),
      startOverlaySelection: () => startedOverlay = true,
      showSelectedTextTranslationAsync: (text, _) =>
      {
        usedSelectedText = text == "selected";
        return Task.CompletedTask;
      });

    await controller.StartSelectionOrTranslateSelectedTextAsync();

    Assert.True(usedSelectedText);
    Assert.False(startedOverlay);
  }

  [Fact]
  public async Task StartSelectionOrTranslateSelectedTextAsync_StartsOverlay_WhenCaptureFails()
  {
    var settings = new SettingsService();
    var startedOverlay = false;
    var controller = new SelectionFlowController(
      settings,
      tryCaptureSelectedTextAsync: _ => Task.FromResult<string?>(null),
      startOverlaySelection: () => startedOverlay = true,
      showSelectedTextTranslationAsync: (_, _) => Task.CompletedTask);

    await controller.StartSelectionOrTranslateSelectedTextAsync();

    Assert.True(startedOverlay);
  }

  [Fact]
  public async Task StartSelectionOrTranslateSelectedTextAsync_IgnoresRepeatedHotkeys_WhileProbeIsPending()
  {
    var pendingText = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var captureCount = 0;
    var overlayCount = 0;
    var controller = new SelectionFlowController(
      new SettingsService(),
      tryCaptureSelectedTextAsync: _ =>
      {
        captureCount++;
        return pendingText.Task;
      },
      startOverlaySelection: () => overlayCount++,
      showSelectedTextTranslationAsync: (_, _) => Task.CompletedTask);

    var first = controller.StartSelectionOrTranslateSelectedTextAsync();
    await controller.StartSelectionOrTranslateSelectedTextAsync();
    Assert.Equal(1, captureCount);

    pendingText.SetResult(null);
    await first;

    Assert.Equal(1, overlayCount);
    await controller.StartSelectionOrTranslateSelectedTextAsync();
    Assert.Equal(2, captureCount);
    Assert.Equal(2, overlayCount);
  }

  [Fact]
  public async Task StartSelectionOrTranslateSelectedTextAsync_AllowsNewSelection_WhileTranslationIsPending()
  {
    var pendingTranslation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var translationCount = 0;
    var controller = new SelectionFlowController(
      new SettingsService(),
      tryCaptureSelectedTextAsync: _ => Task.FromResult<string?>("selected"),
      startOverlaySelection: () => { },
      showSelectedTextTranslationAsync: (_, _) =>
        ++translationCount == 1 ? pendingTranslation.Task : Task.CompletedTask);

    var first = controller.StartSelectionOrTranslateSelectedTextAsync();
    try
    {
      await controller.StartSelectionOrTranslateSelectedTextAsync();
      Assert.Equal(2, translationCount);
    }
    finally
    {
      pendingTranslation.SetResult();
    }
    await first;
  }
}
