using System.Windows;
using System.Windows.Controls;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;

using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Tests;

public sealed class LongScreenshotCoordinatorTests
{
  [Fact]
  public void ConfigureCaptureHooks_AssignsBeforeAndAfterCaptureCallbacks()
  {
    var session = new LongScreenshotSession(new WinRect(0, 0, 100, 100), new LongScreenshotSettings());
    var beforeCalled = false;
    var afterCalled = false;

    LongScreenshotSessionCoordinator.ConfigureCaptureHooks(
      session,
      () => beforeCalled = true,
      () => afterCalled = true);

    session.BeforeCapture?.Invoke();
    session.AfterCapture?.Invoke();

    Assert.True(beforeCalled);
    Assert.True(afterCalled);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void ShouldAutoCopyResult_FollowsScreenshotAutoCopySetting(bool enabled)
  {
    var settings = new AppSettings
    {
      ScreenshotAutoCopy = enabled,
    };

    var shouldAutoCopy = LongScreenshotSessionCoordinator.ShouldAutoCopyResult(settings);

    Assert.Equal(enabled, shouldAutoCopy);
  }

  [Fact]
  public void PrimeProcessedScrollAttemptsAfterBaseline_ConsumesPendingStartupAttempts()
  {
    var processed = LongScreenshotSession.PrimeProcessedScrollAttemptsAfterBaseline(3, 0);

    Assert.Equal(3, processed);
  }

  [Fact]
  public void PrimeProcessedScrollAttemptsAfterBaseline_DoesNotMoveBackward()
  {
    var processed = LongScreenshotSession.PrimeProcessedScrollAttemptsAfterBaseline(2, 5);

    Assert.Equal(5, processed);
  }

  [Fact]
  public void ShouldHandleStartupClick_ReturnsFalse_InsideDebounceWindow()
  {
    var shouldHandle = LongScreenshotControlWindow.ShouldHandleStartupClick(
      shownAtUtc: DateTime.UtcNow,
      nowUtc: DateTime.UtcNow.AddMilliseconds(120));

    Assert.False(shouldHandle);
  }

  [Fact]
  public void ShouldHandleStartupClick_ReturnsTrue_AfterDebounceWindow()
  {
    var shownAt = DateTime.UtcNow;

    var shouldHandle = LongScreenshotControlWindow.ShouldHandleStartupClick(
      shownAtUtc: shownAt,
      nowUtc: shownAt.AddMilliseconds(400));

    Assert.True(shouldHandle);
  }

  [Fact]
  public void ShouldAutoStopForNoChange_ReturnsFalse_BeforeSecondFrameIsAccepted()
  {
    var shouldStop = LongScreenshotSession.ShouldAutoStopForNoChange(
      noChangeCount: 3,
      noChangeRequired: 3,
      acceptedFrames: 1);

    Assert.False(shouldStop);
  }

  [Fact]
  public void ShouldAutoStopForNoChange_ReturnsTrue_AfterSecondFrameIsAccepted()
  {
    var shouldStop = LongScreenshotSession.ShouldAutoStopForNoChange(
      noChangeCount: 3,
      noChangeRequired: 3,
      acceptedFrames: 2);

    Assert.True(shouldStop);
  }

  [Fact]
  public void BuildResultHint_Includes_StopReason_And_FrameCounts()
  {
    var result = new LongScreenshotResult
    {
      StopReason = LongScreenshotStopReason.AutoReachedBottom,
      CapturedFrames = 4,
      AcceptedFrames = 2,
    };

    var hint = LongScreenshotControlWindow.BuildResultHint(result, autoSavedPath: null);

    Assert.Contains("Auto", hint, StringComparison.OrdinalIgnoreCase);
    Assert.Contains("4", hint, StringComparison.Ordinal);
    Assert.Contains("2", hint, StringComparison.Ordinal);
  }

  [Fact]
  public void WrapCaptureHook_InvokesHookThroughDispatcher()
  {
    var invokedOnDispatcher = false;
    var hookCalled = false;

    var wrapped = LongScreenshotSessionCoordinator.WrapCaptureHook(
      () => hookCalled = true,
      callback =>
      {
        invokedOnDispatcher = true;
        callback();
      });

    wrapped();

    Assert.True(invokedOnDispatcher);
    Assert.True(hookCalled);
  }

  [Fact]
  public void ControlWindow_UpdatesMetrics_HidesDuplicateSkipInPendingFix_AndKeepsPreviewToggleInResultState()
  {
    WpfTestThread.Run(() =>
    {
      var window = new LongScreenshotControlWindow();
      try
      {
        var pauseButton = Assert.IsType<Button>(window.FindName("PauseResumeButton"));
        var skipButton = Assert.IsType<Button>(window.FindName("SkipButton"));
        var togglePreview = Assert.IsType<Button>(window.FindName("TogglePreviewButton"));
        var metricsBadge = Assert.IsType<Border>(window.FindName("MetricsBadge"));
        var metricsText = Assert.IsType<TextBlock>(window.FindName("MetricsText"));

        window.UpdateRunState(
          LongScreenshotRunState.Running,
          new LongScreenshotProgress
          {
            RunState = LongScreenshotRunState.Running,
            AcceptedFrames = 3,
            TotalHeightPx = 1840,
            IsAutoScrolling = true,
          },
          new WinRect(0, 0, 400, 600));

        Assert.Equal(Visibility.Visible, metricsBadge.Visibility);
        Assert.Contains("3", metricsText.Text, StringComparison.Ordinal);
        Assert.Contains("1840", metricsText.Text, StringComparison.Ordinal);
        Assert.Equal(Visibility.Visible, pauseButton.Visibility);
        Assert.Equal(Visibility.Collapsed, skipButton.Visibility);

        // PendingFix should show only SkipButton (no duplicate PauseResumeButton)
        window.UpdateRunState(
          LongScreenshotRunState.PendingFix,
          new LongScreenshotProgress
          {
            RunState = LongScreenshotRunState.PendingFix,
            AcceptedFrames = 3,
            TotalHeightPx = 1840,
          },
          new WinRect(0, 0, 400, 600));

        Assert.Equal(Visibility.Collapsed, pauseButton.Visibility);
        Assert.Equal(Visibility.Visible, skipButton.Visibility);

        // Result state keeps TogglePreviewButton accessible when image exists
        window.ShowResultState(
          new LongScreenshotResult
          {
            StopReason = LongScreenshotStopReason.CompletedByUser,
            CapturedFrames = 4,
            AcceptedFrames = 3,
            TotalHeightPx = 1840,
          },
          autoSavedPath: null,
          hasImage: true);

        Assert.Equal(Visibility.Visible, togglePreview.Visibility);
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Fact]
  public void PreviewWindow_InstantiatesStandalone_AndUpdatesProgressAndMarkers()
  {
    WpfTestThread.Run(() =>
    {
      var window = new LongScreenshotPreviewWindow();
      try
      {
        var markerCanvas = Assert.IsType<Canvas>(window.FindName("MarkerCanvas"));
        var metricsBadge = Assert.IsType<Border>(window.FindName("PreviewMetricsBadge"));

        window.UpdateProgress(new LongScreenshotProgress
        {
          RunState = LongScreenshotRunState.PendingFix,
          AcceptedFrames = 2,
          TotalHeightPx = 1200,
          Markers =
          [
            new LongScreenshotMarker(0, LongScreenshotMarkerStatus.Matched, 0.3, 1.2),
            new LongScreenshotMarker(1, LongScreenshotMarkerStatus.Failed, 0.7, 18.5),
          ],
        });

        Assert.Equal(Visibility.Visible, metricsBadge.Visibility);
        Assert.Equal(2, markerCanvas.Children.Count);
      }
      finally
      {
        window.Close();
      }
    });
  }
}
