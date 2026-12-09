using System.Windows.Media;
using System.Windows.Media.Imaging;

using ScreenTranslator.Services;

using Xunit;

namespace ScreenTranslator.Tests;

public sealed class GifKeyDisplayTests
{
  [Fact]
  public void Gesture_PreservesChordAfterRelease_AndExpiresWithoutKeepingTypingHistory()
  {
    var time = TimeSpan.Zero;
    var state = new GifKeyDisplayState(() => time);
    state.OnKeyChanged(0xA2, true);
    state.OnKeyChanged(0xA0, true);
    state.OnKeyChanged(0x53, true);
    Assert.Equal("Ctrl + Shift + S", state.GetText());

    state.OnKeyChanged(0x53, false);
    state.OnKeyChanged(0xA0, false);
    state.OnKeyChanged(0xA2, false);
    time += TimeSpan.FromMilliseconds(900);
    Assert.Equal("Ctrl + Shift + S", state.GetText());
    time += TimeSpan.FromMilliseconds(101);
    Assert.Null(state.GetText());

    state.OnKeyChanged(0x41, true);
    state.OnKeyChanged(0x41, false);
    state.OnKeyChanged(0x42, true);
    Assert.Equal("B", state.GetText());
  }

  [Fact]
  public void Gesture_RemainsWhileHeld_ThenExpiresAfterRelease()
  {
    var time = TimeSpan.Zero;
    var state = new GifKeyDisplayState(() => time);
    state.OnKeyChanged(0x25, true);
    time += TimeSpan.FromSeconds(5);
    Assert.Equal("Left", state.GetText());
    state.OnKeyChanged(0x25, false);
    time += GifKeyDisplayState.DisplayDuration + TimeSpan.FromMilliseconds(1);
    Assert.Null(state.GetText());
  }

  [Fact]
  public void DisabledDisplay_ClearsKeys_AndDoesNotReplayOldChordWhenEnabled()
  {
    var state = new GifKeyDisplayState();
    state.OnKeyChanged(0xA2, true);
    state.OnKeyChanged(0x43, true);
    state.Enabled = false;
    Assert.Null(state.GetText());
    state.OnKeyChanged(0x41, true);
    state.Enabled = true;
    Assert.Null(state.GetText());
    state.OnKeyChanged(0x42, true);
    Assert.Equal("B", state.GetText());
  }

  [Fact]
  public void BothSidesOfModifier_DoNotProduceDuplicateLabels_OrStickAfterRelease()
  {
    var state = new GifKeyDisplayState();
    state.OnKeyChanged(0xA2, true);
    state.OnKeyChanged(0xA3, true);
    state.OnKeyChanged(0xA2, false);
    state.OnKeyChanged(0x43, true);
    Assert.Equal("Ctrl + C", state.GetText());
    state.OnKeyChanged(0x43, false);
    state.OnKeyChanged(0xA3, false);
    state.OnKeyChanged(0x41, true);
    Assert.Equal("A", state.GetText());
  }

  [Fact]
  public void HeldModifierAtStart_IsIncludedWithoutShowingAPhantomKey()
  {
    var state = new GifKeyDisplayState();
    state.SeedPressedModifier(0xA4);
    Assert.Null(state.GetText());
    state.OnKeyChanged(0x09, true);
    Assert.Equal("Alt + Tab", state.GetText());
    state.Reset();
    Assert.Null(state.GetText());
  }

  [Theory]
  [InlineData(0x0D, "Enter")]
  [InlineData(0x26, "Up")]
  [InlineData(0x70, "F1")]
  [InlineData(0x7B, "F12")]
  [InlineData(0x63, "Num 3")]
  [InlineData(0xE7, null)]
  public void KeyLabels_AreReadable_AndIgnoreUnicodeInjectionPackets(int key, string? expected)
  {
    Assert.Equal(expected, GifKeyDisplayState.GetKeyLabel(key));
  }

  [Fact]
  public void Renderer_BurnsBadgeIntoFrozenFrame_WithoutChangingSourceOrPixelsOutsideBadge()
  {
    var frame = CreateWhiteFrame(640, 360);
    var rendered = GifKeyOverlayRenderer.Render(frame, "Ctrl + Shift + S");
    var pixels = ReadPixels(rendered);
    Assert.True(rendered.IsFrozen);
    Assert.Equal(640, rendered.PixelWidth);
    Assert.Equal(360, rendered.PixelHeight);
    Assert.All(ReadPixels(frame), value => Assert.Equal((byte)255, value));
    Assert.All(pixels.Take(640 * 260 * 4), value => Assert.Equal((byte)255, value));
    Assert.Contains(pixels.Skip(640 * 260 * 4), value => value < 100);
    Assert.All(pixels.Where((_, index) => index % 4 == 3), value => Assert.Equal((byte)255, value));
  }

  [Fact]
  public void Renderer_WithoutKeys_ReturnsOriginalFrame_AndHandlesTinyRegions()
  {
    var frame = CreateWhiteFrame(640, 360);
    Assert.Same(frame, GifKeyOverlayRenderer.Render(frame, null));
    var tiny = CreateWhiteFrame(20, 20);
    Assert.Same(tiny, GifKeyOverlayRenderer.Render(tiny, "Ctrl + Shift + S"));
    var narrow = GifKeyOverlayRenderer.Render(CreateWhiteFrame(40, 24), "Ctrl + Alt + Shift + S");
    Assert.True(narrow.IsFrozen);
    Assert.Equal(40, narrow.PixelWidth);
    Assert.Equal(24, narrow.PixelHeight);
  }

  internal static BitmapSource CreateWhiteFrame(int width, int height)
  {
    var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
    var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
    frame.Freeze();
    return frame;
  }

  internal static byte[] ReadPixels(BitmapSource frame)
  {
    var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
    frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
    return pixels;
  }
}
