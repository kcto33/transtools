using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using Screen = System.Windows.Forms.Screen;
using WpfButton = System.Windows.Controls.Button;
using WpfImage = System.Windows.Controls.Image;
using WpfItemsControl = System.Windows.Controls.ItemsControl;
using WpfMouse = System.Windows.Input.Mouse;
using WpfMouseButton = System.Windows.Input.MouseButton;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace ScreenTranslator.Tests;

public sealed class LookupWindowTests
{
  [Fact]
  public void DistantRegionsAreCroppedSeparatelyFromTheFrozenDesktop()
  {
    byte[] pixels = [11, 22, 33, 44, 55, 66, 77, 88];
    var image = BitmapSource.Create(8, 1, 96, 96, PixelFormats.Gray8, null, pixels, 8);
    image.Freeze();
    var origin = new System.Drawing.Point(-4, 0);

    var left = ScreenshotOverlayWindow.CropDesktopRegion(image, origin, new Rectangle(-5, 0, 3, 1));
    var right = ScreenshotOverlayWindow.CropDesktopRegion(image, origin, new Rectangle(2, 0, 2, 1));

    Assert.NotNull(left);
    Assert.NotNull(right);
    Assert.Equal(2, left.PixelWidth);
    Assert.Equal(2, right.PixelWidth);
    var result = new byte[2];
    left.CopyPixels(result, 2, 0);
    Assert.Equal(new byte[] { 11, 22 }, result);
    right.CopyPixels(result, 2, 0);
    Assert.Equal(new byte[] { 77, 88 }, result);
  }

  [Fact]
  public Task TheUserCanExpandDetailsWithoutIntroducingAnotherWindow() => WithBubbleAsync(bubble =>
  {
    bubble.SetAnswer(new LookupAnswer("一句结论", "展开后显示的细节"));
    var summary = (WpfTextBlock)bubble.FindName("Summary");
    var details = (WpfScrollViewer)bubble.FindName("DetailsPanel");

    Assert.Equal("一句结论", summary.Text);
    Assert.Equal(Visibility.Collapsed, details.Visibility);
    ToggleDetails(bubble);
    Assert.Equal(Visibility.Visible, details.Visibility);
    ToggleDetails(bubble);
    Assert.Equal(Visibility.Collapsed, details.Visibility);
  });

  [Fact]
  public async Task VoiceStartsOnThePressAndSendsOnlyOnceOnRelease()
  {
    var holds = new List<Task<bool>>();
    await WithBubbleAsync(bubble =>
    {
      var button = (WpfButton)bubble.FindName("VoiceButton");
      bubble.VoiceHoldStarted += holds.Add;

      button.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
      Assert.Empty(holds);
      Assert.True(RaiseVoiceButtonEvent(button, UIElement.PreviewMouseLeftButtonDownEvent).Handled);
      var hold = Assert.Single(holds);
      Assert.False(hold.IsCompleted);
      RaiseVoiceButtonEvent(button, UIElement.PreviewMouseLeftButtonDownEvent);
      Assert.Single(holds);

      Assert.True(RaiseVoiceButtonEvent(button, UIElement.PreviewMouseLeftButtonUpEvent).Handled);
      Assert.True(hold.IsCompletedSuccessfully);
    });

    Assert.True(await Assert.Single(holds).WaitAsync(TimeSpan.FromSeconds(2)));
  }

  [Fact]
  public async Task VoiceHoldIsCanceledOnCaptureLossOrBubbleClose()
  {
    var holds = new List<Task<bool>>();
    await WithBubbleAsync(bubble =>
    {
      var button = (WpfButton)bubble.FindName("VoiceButton");
      bubble.VoiceHoldStarted += holds.Add;
      RaiseVoiceButtonEvent(button, UIElement.PreviewMouseLeftButtonDownEvent);
      button.RaiseEvent(new WpfMouseEventArgs(WpfMouse.PrimaryDevice, 0) { RoutedEvent = WpfMouse.LostMouseCaptureEvent });
      RaiseVoiceButtonEvent(button, UIElement.PreviewMouseLeftButtonUpEvent);
      RaiseVoiceButtonEvent(button, UIElement.PreviewMouseLeftButtonDownEvent);
    });

    Assert.Equal(2, holds.Count);
    Assert.False(await holds[0].WaitAsync(TimeSpan.FromSeconds(2)));
    Assert.False(await holds[1].WaitAsync(TimeSpan.FromSeconds(2)));
  }

  [Fact]
  public async Task VoiceTranscriptCanBeExpandedAndRetriedWithASeparateHold()
  {
    var retries = new List<Task<bool>>();
    await WithBubbleAsync(bubble =>
    {
      bubble.SetAnswer(new LookupAnswer("Short answer"));
      bubble.SetVoiceTranscript("Recognized question");
      var details = (WpfScrollViewer)bubble.FindName("DetailsPanel");
      var transcript = (WpfTextBlock)bubble.FindName("VoiceTranscriptText");
      var retry = (WpfButton)bubble.FindName("VoiceRetryButton");
      var mic = (WpfButton)bubble.FindName("VoiceButton");
      bubble.VoiceHoldStarted += _ => throw new InvalidOperationException("A retry started the ordinary voice hold.");
      bubble.VoiceRetryHoldStarted += retries.Add;

      Assert.Equal(Visibility.Collapsed, details.Visibility);
      Assert.False(retry.IsEnabled);
      ToggleDetails(bubble);
      Assert.Equal(Visibility.Visible, details.Visibility);
      Assert.Equal("Recognized question", transcript.Text);
      Assert.True(retry.IsEnabled);

      RaiseVoiceButtonEvent(retry, UIElement.PreviewMouseLeftButtonDownEvent);
      var hold = Assert.Single(retries);
      RaiseVoiceButtonEvent(mic, UIElement.PreviewMouseLeftButtonUpEvent);
      Assert.False(hold.IsCompleted);
      RaiseVoiceButtonEvent(retry, UIElement.PreviewMouseLeftButtonUpEvent);
      Assert.True(hold.IsCompletedSuccessfully);
    });

    Assert.True(await Assert.Single(retries).WaitAsync(TimeSpan.FromSeconds(2)));
  }

  [Fact]
  public Task OnlyAnOutsideMouseDownDismissesTheBubble() => WithBubbleAsync(bubble =>
  {
    var otherWindow = new IntPtr(1);
    bubble.ShowAt(TestAnchor());
    var bubbleWindow = new WindowInteropHelper(bubble).Handle;

    bubble.ObserveMouseInput(NativeMethods.WM_LBUTTONDOWN, bubbleWindow);
    bubble.ObserveMouseInput(0x0200, otherWindow); // Mouse move
    bubble.ObserveMouseInput(0x0202, otherWindow); // Mouse up
    DrainDispatcher(bubble);
    Assert.True(bubble.IsVisible);

    bubble.ObserveMouseInput(NativeMethods.WM_RBUTTONDOWN, otherWindow);
    DrainDispatcher(bubble);
    Assert.False(bubble.IsVisible);
  }, () => new IntPtr(1));

  [Fact]
  public Task ARealForegroundChangeDismissesTheNonactivatingBubble()
  {
    var foreground = new IntPtr(1);
    return WithBubbleAsync(bubble =>
    {
      bubble.ShowAt(TestAnchor());
      foreground = IntPtr.Zero;
      bubble.CheckForegroundWindow();
      Assert.True(bubble.IsVisible);

      foreground = new IntPtr(2);
      bubble.CheckForegroundWindow();
      Assert.False(bubble.IsVisible);
    }, () => foreground);
  }

  [Fact]
  public Task SupplementalSelectionHideDiscardsQueuedDismissalsAndResetsTheForeground()
  {
    var foreground = new IntPtr(1);
    return WithBubbleAsync(bubble =>
    {
      var closed = false;
      bubble.Closed += (_, _) => closed = true;
      bubble.ShowAt(TestAnchor());
      bubble.ObserveMouseInput(NativeMethods.WM_LBUTTONDOWN, new IntPtr(2));
      bubble.Hide();

      foreground = new IntPtr(2);
      bubble.CheckForegroundWindow();
      Assert.False(closed);
      bubble.ShowAt(TestAnchor());
      bubble.CheckForegroundWindow();
      DrainDispatcher(bubble);
      Assert.True(bubble.IsVisible);

      foreground = new IntPtr(3);
      bubble.CheckForegroundWindow();
      Assert.True(closed);
    }, () => foreground);
  }

  [Fact]
  public Task SupplementModeKeepsTheBubbleAcrossFocusChangesUntilItEnds()
  {
    var foreground = new IntPtr(1);
    return WithBubbleAsync(bubble =>
    {
      bubble.ShowAt(TestAnchor());
      var status = (WpfTextBlock)bubble.FindName("SupplementStatus");
      var submit = (WpfButton)bubble.FindName("SubmitSelectionsButton");
      var mic = (WpfButton)bubble.FindName("VoiceButton");
      bubble.ObserveMouseInput(NativeMethods.WM_LBUTTONDOWN, new IntPtr(2));
      bubble.SetSupplementMode([new LookupInput("First selection")], lookupHotkey: "Ctrl+Alt+Q");
      DrainDispatcher(bubble);
      Assert.True(bubble.IsVisible);
      Assert.Contains("Ctrl+Alt+Q", status.Text);
      Assert.False(submit.IsEnabled);
      Assert.False(mic.IsEnabled);

      foreground = new IntPtr(2);
      bubble.CheckForegroundWindow();
      bubble.ObserveMouseInput(NativeMethods.WM_LBUTTONDOWN, new IntPtr(2));
      DrainDispatcher(bubble);
      Assert.True(bubble.IsVisible);

      bubble.Hide();
      bubble.ShowAt(TestAnchor());
      bubble.SetSupplementMode([new LookupInput("First selection"), new LookupInput("Second selection")],
        canSubmit: true, lookupHotkey: "Ctrl+Alt+Q");
      Assert.Contains("2", status.Text);
      Assert.True(submit.IsEnabled);
      bubble.SetSelecting(true);
      Assert.False(submit.IsEnabled);
      bubble.SetSelecting(false);

      bubble.SetSupplementMode(null);
      Assert.Equal(Visibility.Collapsed, status.Visibility);
      bubble.CheckForegroundWindow();
      Assert.True(bubble.IsVisible);
      foreground = new IntPtr(3);
      bubble.CheckForegroundWindow();
      Assert.False(bubble.IsVisible);
    }, () => foreground);
  }

  [Fact]
  public Task SupplementPreviewShowsSelectionContentsAndRemovesTheExactItem() => WithBubbleAsync(bubble =>
  {
    var firstText = new LookupInput("Selected words\nSecond line");
    var duplicateText = new LookupInput(firstText.Text);
    var capture = new LookupInput(null, CreateScreenshot(), "image/png");
    var unreadable = new LookupInput(null, [0xFF, 0x00], "image/png");
    var preview = (WpfButton)bubble.FindName("PreviewSelectionsButton");
    var panel = (WpfScrollViewer)bubble.FindName("SelectionPreviewPanel");
    var list = (WpfItemsControl)bubble.FindName("SelectionPreviewList");
    var empty = (WpfTextBlock)bubble.FindName("EmptySelectionPreview");
    var submit = (WpfButton)bubble.FindName("SubmitSelectionsButton");
    var removed = new List<LookupInput>();
    bubble.RemoveSelectionRequested += removed.Add;
    bubble.SetSupplementMode([firstText, capture, duplicateText, unreadable], canSubmit: true);
    bubble.ShowAt(TestAnchor());

    Assert.Equal(Visibility.Collapsed, panel.Visibility);
    Assert.Null(list.ItemsSource);
    preview.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    bubble.UpdateLayout();

    Assert.Equal(Visibility.Visible, panel.Visibility);
    Assert.InRange(panel.ActualHeight, 1, 150);
    Assert.Equal(4, list.Items.Count);
    Assert.Equal(firstText.Text, PreviewControl<WpfTextBlock>(list, 0, "SelectionPreviewText").Text);
    var image = Assert.IsAssignableFrom<BitmapSource>(PreviewControl<WpfImage>(list, 1, "SelectionThumbnail").Source);
    Assert.InRange(image.PixelWidth, 1, 240);
    Assert.Equal(image.PixelWidth * 2 / 5, image.PixelHeight);
    Assert.Equal(Visibility.Collapsed, PreviewControl<WpfImage>(list, 3, "SelectionThumbnail").Visibility);
    Assert.NotEmpty(PreviewControl<WpfTextBlock>(list, 3, "SelectionPreviewText").Text);

    var removeDuplicate = PreviewControl<WpfButton>(list, 2, "RemoveLookupSelectionButton");
    removeDuplicate.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    Assert.Same(duplicateText, Assert.Single(removed));
    bubble.SetSupplementMode([firstText, capture, unreadable], canSubmit: true);
    bubble.UpdateLayout();
    Assert.Equal(Visibility.Visible, panel.Visibility);
    Assert.Equal(3, list.Items.Count);
    Assert.Same(image, PreviewControl<WpfImage>(list, 1, "SelectionThumbnail").Source);

    bubble.SetSupplementMode([], canSubmit: true);
    Assert.Equal(Visibility.Visible, panel.Visibility);
    Assert.Equal(Visibility.Visible, empty.Visibility);
    Assert.False(submit.IsEnabled);
    bubble.SetSupplementMode(null);
    Assert.Equal(Visibility.Collapsed, panel.Visibility);
    Assert.Null(list.ItemsSource);
  }, () => new IntPtr(1));

  [Fact]
  public Task FailedLookupCanBeRetriedWithoutHoverOnlyWhenIdle() => WithBubbleAsync(bubble =>
  {
    var retry = (WpfButton)bubble.FindName("RetryLookupButton");
    var actions = (FrameworkElement)bubble.FindName("Actions");
    var clicks = 0;
    bubble.RetryRequested += (_, _) => clicks++;
    Assert.Equal(Visibility.Collapsed, retry.Visibility);

    bubble.SetRetryAvailable(true);
    Assert.Equal(Visibility.Visible, actions.Visibility);
    Assert.Equal(Visibility.Visible, retry.Visibility);
    Assert.True(retry.IsEnabled);

    bubble.SetQueryRunning(true);
    retry.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    Assert.False(retry.IsEnabled);
    bubble.SetQueryRunning(false);
    bubble.SetSelecting(true);
    retry.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    Assert.False(retry.IsEnabled);
    bubble.SetSelecting(false);
    bubble.SetVoiceActivity("Lookup_VoiceRecording", recording: true);
    retry.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    Assert.False(retry.IsEnabled);
    bubble.SetVoiceActivity(null);
    bubble.SetSupplementMode([new LookupInput("An input")]);
    Assert.Equal(Visibility.Collapsed, retry.Visibility);
    retry.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    Assert.Equal(0, clicks);

    bubble.SetSupplementMode(null);
    retry.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
    Assert.Equal(1, clicks);
    bubble.SetRetryAvailable(false);
    Assert.Equal(Visibility.Collapsed, retry.Visibility);
  });

  [Fact]
  public void ClampToWorkingAreaKeepsInBoundsPositionAndClampsOverflow()
  {
    var work = new Rectangle(0, 0, 1920, 1040);

    Assert.Equal(new System.Drawing.Point(500, 400),
      LookupBubbleWindow.ClampToWorkingArea(500, 400, new System.Drawing.Size(320, 90), work));
    Assert.Equal(new System.Drawing.Point(1592, 942),
      LookupBubbleWindow.ClampToWorkingArea(1700, 980, new System.Drawing.Size(320, 90), work));
    Assert.Equal(new System.Drawing.Point(8, 8),
      LookupBubbleWindow.ClampToWorkingArea(-20, -10, new System.Drawing.Size(320, 90), work));
  }

  [Fact]
  public Task ExpandingDetailsKeepsTheBubbleTopLeftAnchoredInsteadOfJumpingUpward() => WithBubbleAsync(bubble =>
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    bubble.SetAnswer(new LookupAnswer("一句结论", "第一行详情\n第二行详情\n第三行详情\n第四行详情"));
    bubble.ShowAt(new Rectangle(work.Left + work.Width / 3, work.Top + work.Height / 3, 16, 16));
    var initial = NativeBounds(bubble);

    ToggleDetails(bubble);
    bubble.UpdateLayout();
    var expanded = NativeBounds(bubble);

    Assert.Equal(initial.Location, expanded.Location);
    Assert.True(expanded.Bottom > initial.Bottom);
  });

  [Fact]
  public Task StreamingTheAnswerNearTheRightEdgeKeepsAllTextInBounds() => WithBubbleAsync(bubble =>
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    bubble.ShowAt(new Rectangle(work.Right - 54, work.Top + work.Height / 2, 16, 16));
    var initial = NativeBounds(bubble);

    bubble.SetAnswer(new LookupAnswer("This streaming answer grows the popup well beyond the width of its waiting indicator."));
    bubble.UpdateLayout();
    var answered = NativeBounds(bubble);

    Assert.True(answered.Width > initial.Width);
    Assert.True(answered.Right <= work.Right - 8);
    Assert.True(answered.Left < initial.Left);
  });

  [Fact]
  public Task ExpandingNearTheBottomEdgeKeepsAllControlsInBounds() => WithBubbleAsync(bubble =>
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    bubble.SetAnswer(new LookupAnswer("一句结论", "第一行详情\n第二行详情\n第三行详情\n第四行详情"));
    bubble.ShowAt(new Rectangle(work.Left + work.Width / 3, work.Bottom - 32, 16, 16));
    var initial = NativeBounds(bubble);

    ToggleDetails(bubble);
    bubble.UpdateLayout();
    var expanded = NativeBounds(bubble);

    Assert.True(expanded.Height > initial.Height);
    Assert.True(expanded.Bottom <= work.Bottom - 8);
    Assert.Equal(initial.Left, expanded.Left);
    Assert.True(expanded.Top < initial.Top);
  });

  private static Rectangle NativeBounds(LookupBubbleWindow bubble)
  {
    var hwnd = new WindowInteropHelper(bubble).Handle;
    Assert.True(NativeMethods.GetWindowRect(hwnd, out var rect));
    return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
  }

  private static byte[] CreateScreenshot()
  {
    const int width = 720;
    const int height = 288;
    var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, new byte[width * height], width);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(image));
    using var stream = new MemoryStream();
    encoder.Save(stream);
    return stream.ToArray();
  }

  private static T PreviewControl<T>(WpfItemsControl list, int index, string name) where T : FrameworkElement
  {
    var container = Assert.IsType<System.Windows.Controls.ContentPresenter>(list.ItemContainerGenerator.ContainerFromIndex(index));
    return Assert.IsType<T>(container.ContentTemplate.FindName(name, container));
  }

  private static void ToggleDetails(LookupBubbleWindow bubble) =>
    ((WpfButton)bubble.FindName("SummaryButton")).RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));

  private static WpfMouseButtonEventArgs RaiseVoiceButtonEvent(WpfButton button, RoutedEvent routedEvent)
  {
    var args = new WpfMouseButtonEventArgs(WpfMouse.PrimaryDevice, 0, WpfMouseButton.Left) { RoutedEvent = routedEvent };
    button.RaiseEvent(args);
    return args;
  }

  private static Rectangle TestAnchor()
  {
    var work = Screen.PrimaryScreen!.WorkingArea;
    return new Rectangle(work.Left + work.Width / 3, work.Top + work.Height / 3, 16, 16);
  }

  private static void DrainDispatcher(LookupBubbleWindow bubble) =>
    bubble.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

  private static Task WithBubbleAsync(Action<LookupBubbleWindow> check, Func<IntPtr>? getForegroundWindow = null)
  {
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      try
      {
        var bubble = new LookupBubbleWindow(new LookupSettings(), new BubbleSettings(), getForegroundWindow);
        var closed = false;
        bubble.Closed += (_, _) => closed = true;
        try
        {
          check(bubble);
        }
        finally
        {
          if (!closed)
            bubble.Close();
        }
        complete.SetResult();
      }
      catch (Exception ex)
      {
        complete.SetException(ex);
      }
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
  }
}
