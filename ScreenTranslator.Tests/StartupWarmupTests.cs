using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using Screen = System.Windows.Forms.Screen;

namespace ScreenTranslator.Tests;

public sealed class StartupWarmupTests
{
  [Fact]
  public async Task ClipboardThread_RunsWorkOnBackgroundSta_AndSkipsCancelledWork()
  {
    var callerThread = Environment.CurrentManagedThreadId;
    var result = await ClipboardThread.InvokeAsync(
      () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState(), Thread.CurrentThread.IsBackground),
      CancellationToken.None);

    Assert.NotEqual(callerThread, result.Item1);
    Assert.Equal(ApartmentState.STA, result.Item2);
    Assert.True(result.Item3);

    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var ran = false;
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClipboardThread.InvokeAsync(() => ran = true, cts.Token));
    Assert.False(ran);
  }

  [Fact]
  public async Task ClipboardThread_CancellationReturnsWhileAnOleCallIsStillBlocked()
  {
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    using var cts = new CancellationTokenSource();
    var operation = ClipboardThread.InvokeAsync(() =>
    {
      started.SetResult();
      release.Wait();
      return true;
    }, cts.Token);

    try
    {
      await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
      cts.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(2)));
    }
    finally
    {
      release.Set();
    }

    Assert.True(await ClipboardThread.InvokeAsync(() => true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void OverlayHandle_CanBePreparedWithoutShowingOrTakingInput(bool screenshot)
  {
    WpfTestThread.Run(() =>
    {
      Window window = screenshot
        ? new ScreenshotOverlayWindow(new AppSettings(), (_, _, _, _) => { })
        : new OverlayWindow(Screen.PrimaryScreen!);
      var foreground = GetForegroundWindow();
      var captured = Mouse.Captured;
      try
      {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();

        Assert.False(IsWindowVisible(hwnd));
        Assert.False(window.IsVisible);
        Assert.Equal(foreground, GetForegroundWindow());
        Assert.Same(captured, Mouse.Captured);
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void WarmUpWindow_ClosesHiddenWindowWithoutStartingSelection(bool screenshot)
  {
    WpfTestThread.Run(() =>
    {
      Window window = screenshot
        ? new ScreenshotOverlayWindow(new AppSettings(), (_, _, _, _) => { })
        : new OverlayWindow(Screen.PrimaryScreen!);
      var loaded = false;
      var closed = false;
      window.Loaded += (_, _) => loaded = true;
      window.Closed += (_, _) => closed = true;

      StartupWarmupService.WarmUpWindow(window);

      Assert.True(closed);
      Assert.False(loaded);
      Assert.False(window.IsVisible);
    });
  }

  [DllImport("user32.dll")]
  private static extern bool IsWindowVisible(IntPtr hwnd);

  [DllImport("user32.dll")]
  private static extern IntPtr GetForegroundWindow();
}
