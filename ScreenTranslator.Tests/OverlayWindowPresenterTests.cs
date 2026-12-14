using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

using ScreenTranslator.Interop;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;

using Xunit;

using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Tests;

public sealed class OverlayWindowPresenterTests
{
  [Fact]
  public void HandleWindowMessage_SuppressesWmEraseBkgnd()
  {
    var handled = false;

    var result = OverlayWindowPresenter.HandleWindowMessage(NativeMethods.WM_ERASEBKGND, ref handled);

    Assert.True(handled);
    Assert.Equal(new IntPtr(1), result);
  }

  [Fact]
  public void HandleWindowMessage_PassesThroughOtherMessages()
  {
    var handled = false;

    var result = OverlayWindowPresenter.HandleWindowMessage(NativeMethods.WM_KEYDOWN, ref handled);

    Assert.False(handled);
    Assert.Equal(IntPtr.Zero, result);
  }

  [Fact]
  public void OverlayWindows_UseManualStartupLocation_AndUnifiedCaptureEdgeRing()
  {
    var rectXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "ScreenshotOverlayWindow.xaml"));
    var freeformXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "FreeformScreenshotWindow.xaml"));
    var translateXaml = File.ReadAllText(GetSourceFilePath("ScreenTranslator", "Windows", "OverlayWindow.xaml"));

    Assert.Contains("WindowStartupLocation=\"Manual\"", rectXaml, StringComparison.Ordinal);
    Assert.Contains("WindowStartupLocation=\"Manual\"", freeformXaml, StringComparison.Ordinal);
    Assert.Contains("WindowStartupLocation=\"Manual\"", translateXaml, StringComparison.Ordinal);

    Assert.Contains("x:Name=\"CaptureEdgeRing\"", rectXaml, StringComparison.Ordinal);
    Assert.Contains("x:Name=\"CaptureEdgeRing\"", freeformXaml, StringComparison.Ordinal);
    Assert.Contains("x:Name=\"CaptureEdgeRing\"", translateXaml, StringComparison.Ordinal);

    Assert.DoesNotContain("Background=\"#66000000\"", translateXaml, StringComparison.Ordinal);
  }

  [Fact]
  public void CalculateClampedCutoutRect_ClampsSelectionToOverlayBounds()
  {
    var overlay = new Rect(0, 0, 1920, 1080);

    var clamped = ScreenshotOverlayWindow.CalculateClampedCutoutRect(overlay, new Rect(-20, 100, 300, 1100));

    Assert.Equal(new Rect(0, 100, 280, 980), clamped);
    Assert.Equal(Rect.Empty, ScreenshotOverlayWindow.CalculateClampedCutoutRect(overlay, null));
    Assert.Equal(Rect.Empty, ScreenshotOverlayWindow.CalculateClampedCutoutRect(overlay, new Rect(10, 10, 0, 50)));
  }

  [Fact]
  public void ShouldShowDarkOverlay_StaysHiddenUntilSelectionOrLookupExists()
  {
    Assert.False(ScreenshotOverlayWindow.ShouldShowDarkOverlay(0, Rect.Empty));
    Assert.False(ScreenshotOverlayWindow.ShouldShowDarkOverlay(0, new Rect(10, 10, 0, 20)));
    Assert.True(ScreenshotOverlayWindow.ShouldShowDarkOverlay(0, new Rect(10, 10, 100, 80)));
    Assert.True(ScreenshotOverlayWindow.ShouldShowDarkOverlay(1, Rect.Empty));
  }

  [Fact]
  public void ShouldShowCaptureEdgeRing_OnlyWhenWaitingToSelect()
  {
    Assert.True(ScreenshotOverlayWindow.ShouldShowCaptureEdgeRing(isSelecting: false, isEditMode: false, lookupSelectionCount: 0));
    Assert.False(ScreenshotOverlayWindow.ShouldShowCaptureEdgeRing(isSelecting: true, isEditMode: false, lookupSelectionCount: 0));
    Assert.False(ScreenshotOverlayWindow.ShouldShowCaptureEdgeRing(isSelecting: false, isEditMode: true, lookupSelectionCount: 0));
    Assert.False(ScreenshotOverlayWindow.ShouldShowCaptureEdgeRing(isSelecting: false, isEditMode: false, lookupSelectionCount: 1));
  }

  [Fact]
  public void ShouldRenderSelectedImagePreview_ReturnsFalseUntilAnnotationsExist()
  {
    Assert.False(ScreenshotOverlayWindow.ShouldRenderSelectedImagePreview(null));

    var session = new ScreenshotAnnotationSession(
      new Size(100, 100),
      new RectangleGeometry(new Rect(0, 0, 100, 100)));
    Assert.False(ScreenshotOverlayWindow.ShouldRenderSelectedImagePreview(session));

    session.CommitRectangle(new Rect(10, 10, 40, 40), Colors.Red, 3);
    Assert.True(ScreenshotOverlayWindow.ShouldRenderSelectedImagePreview(session));

    session.ClearAnnotations();
    Assert.False(ScreenshotOverlayWindow.ShouldRenderSelectedImagePreview(session));
  }

  [Fact]
  public void Attach_PositionsAndCloaksHiddenWindow_WithoutShowingIt()
  {
    WpfTestThread.Run(() =>
    {
      var window = new Window
      {
        WindowStyle = WindowStyle.None,
        WindowStartupLocation = WindowStartupLocation.Manual,
        ShowInTaskbar = false,
        ShowActivated = false,
        Width = 200,
        Height = 120,
      };
      using var presenter = new OverlayWindowPresenter();
      try
      {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        presenter.Attach(window, new WinRect(0, 0, 320, 180), cloakOnAttach: true);

        Assert.False(IsWindowVisible(hwnd));
        Assert.False(window.IsVisible);
        Assert.False(presenter.IsRevealPending);
      }
      finally
      {
        presenter.CloakForHideOrClose();
        presenter.Dispose();
        window.Close();
      }
    });
  }

  private static string GetSourceFilePath(params string[] relativeParts)
  {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
      var candidate = Path.Combine([directory.FullName, .. relativeParts]);
      if (File.Exists(candidate))
      {
        return candidate;
      }

      directory = directory.Parent;
    }

    throw new FileNotFoundException($"Could not find source file: {Path.Combine(relativeParts)}");
  }

  [DllImport("user32.dll")]
  private static extern bool IsWindowVisible(IntPtr hwnd);
}
