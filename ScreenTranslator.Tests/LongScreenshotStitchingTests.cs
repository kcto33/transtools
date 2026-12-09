using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LongScreenshotStitchingTests
{
  [Theory]
  [InlineData(1)]
  [InlineData(3)]
  [InlineData(7)]
  [InlineData(47)]
  [InlineData(121)]
  [InlineData(153)]
  public void Matcher_AlignsTextAtTheExactPixel_IncludingTinyAndNonMultipleOfFourScrolls(int shift)
  {
    using var document = CreateDocument();
    using var first = Capture(document, 0);
    using var next = Capture(document, shift);

    var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(first), LongScreenshotFrameMatcher.Read(next));

    Assert.True(match.IsMatch, $"shift={shift}, error={match.MadPercent}");
    Assert.Equal(first.Height - shift, match.OverlapPx);
  }

  [Fact]
  public void Session_AnchorsTheJoin_WhenEarlierPostsChangeHeightBetweenFrames()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using var first = Capture(document, 0);
    using var next = Capture(document, 47);
    using (var reflowedTop = document.Clone(new Rectangle(0, 55, document.Width, 100), PixelFormat.Format32bppArgb))
    using (var graphics = Graphics.FromImage(next))
      graphics.DrawImageUnscaled(reflowedTop, 0, 0);

    var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(first), LongScreenshotFrameMatcher.Read(next));
    Assert.True(match.IsMatch, $"error={match.MadPercent}");
    Assert.True(match.UsedTailAnchor);
    Assert.Equal(first.Height - 47, match.OverlapPx);
    session.InitializeBaseline(first);
    Assert.Null(session.ProcessCapturedFrame(next, isAutoScrolling: true));
    session.FinishSession(LongScreenshotStopReason.CompletedByUser);

    var result = Assert.IsType<LongScreenshotResult>(session.GetResult());
    using var expected = document.Clone(new Rectangle(0, 0, document.Width, 287), PixelFormat.Format32bppArgb);
    Assert.Equal(ReadPixels(expected), ReadPixels(Assert.IsAssignableFrom<BitmapSource>(result.Image)));
  }

  [Fact]
  public void Session_ReplacesAnUnstableTailAcrossSeveralSmallSegments_WithoutDuplicatingRows()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using (var first = Capture(document, 0)) session.InitializeBaseline(first);
    foreach (var top in new[] { 1, 4, 17 })
    {
      using var frame = Capture(document, top);
      Assert.Null(session.ProcessCapturedFrame(frame, isAutoScrolling: false));
    }
    using var previous = Capture(document, 17);
    using var next = Capture(document, 64);
    using (var reflowedTop = document.Clone(new Rectangle(0, 72, document.Width, 70), PixelFormat.Format32bppArgb))
    using (var graphics = Graphics.FromImage(next))
    {
      graphics.DrawImageUnscaled(reflowedTop, 0, 0);
      graphics.FillRectangle(Brushes.White, 0, 167, document.Width, 26);
      using var font = new Font("Segoe UI", 10);
      graphics.DrawString("Updated row after loading", font, Brushes.Black, 8, 173);
    }
    var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(previous), LongScreenshotFrameMatcher.Read(next));
    Assert.True(match.IsMatch, $"{match}");
    Assert.True(match.TrimPreviousBottomPx > 17, $"{match}");
    Assert.Equal(47, next.Height - match.OverlapPx - match.TrimPreviousBottomPx);
    Assert.Null(session.ProcessCapturedFrame(next, isAutoScrolling: false));
    session.FinishSession(LongScreenshotStopReason.CompletedByUser);

    using var expected = new Bitmap(document.Width, 304, PixelFormat.Format32bppArgb);
    using (var graphics = Graphics.FromImage(expected))
    {
      var prefixHeight = 257 - match.TrimPreviousBottomPx;
      using var prefix = document.Clone(new Rectangle(0, 0, document.Width, prefixHeight), PixelFormat.Format32bppArgb);
      using var suffix = next.Clone(new Rectangle(0, match.OverlapPx, next.Width, next.Height - match.OverlapPx), PixelFormat.Format32bppArgb);
      graphics.DrawImageUnscaled(prefix, 0, 0);
      graphics.DrawImageUnscaled(suffix, 0, prefixHeight);
    }
    var result = Assert.IsType<LongScreenshotResult>(session.GetResult());
    Assert.Equal(304, result.TotalHeightPx);
    Assert.Equal(ReadPixels(expected), ReadPixels(Assert.IsAssignableFrom<BitmapSource>(result.Image)));
  }

  [Fact]
  public void Matcher_RejectsAnAmbiguousRepeatedTail()
  {
    using var document = new Bitmap(300, 1600, PixelFormat.Format32bppArgb);
    using (var graphics = Graphics.FromImage(document))
    {
      graphics.Clear(Color.White);
      using var font = new Font("Segoe UI", 10);
      for (var y = 0; y < document.Height; y += 40)
        graphics.DrawString("Reply 1   Like 1", font, Brushes.Gray, 8, y);
    }
    using var first = Capture(document, 0);
    using var next = Capture(document, 47);
    Assert.False(LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(first), LongScreenshotFrameMatcher.Read(next)).IsMatch);
  }

  [Fact]
  public void Matcher_DetectsScrollingText_WhenBothBottomStripsAreBlank()
  {
    using var document = CreateDocument(sparse: true);
    using var first = Capture(document, 0);
    using var next = Capture(document, 13);
    var previous = LongScreenshotFrameMatcher.Read(first);
    var current = LongScreenshotFrameMatcher.Read(next);

    Assert.True(LongScreenshotFrameMatcher.CalculateDifference(previous, current) > 1.2);
    var match = LongScreenshotFrameMatcher.Match(previous, current);
    Assert.True(match.IsMatch, $"error={match.MadPercent}");
    Assert.Equal(first.Height - 13, match.OverlapPx);
  }

  [Fact]
  public void Session_ReplaysSeveralScrolls_WithoutDuplicatingOrDroppingTextPixels()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    var positions = new[] { 0, 1, 4, 17, 54, 117, 173 };
    using (var first = Capture(document, positions[0])) session.InitializeBaseline(first);
    foreach (var position in positions.Skip(1))
    {
      using var frame = Capture(document, position);
      using var previous = Capture(document, positions[Array.IndexOf(positions, position) - 1]);
      var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(previous), LongScreenshotFrameMatcher.Read(frame));
      Assert.True(match.FixedLeftPx == 0 && match.FixedRightPx == 0,
        $"position={position}, left={match.FixedLeftPx}, right={match.FixedRightPx}");
      Assert.Null(session.ProcessCapturedFrame(frame, isAutoScrolling: false));
      Assert.Equal(LongScreenshotRunState.Running, session.RunState);
    }
    session.FinishSession(LongScreenshotStopReason.CompletedByUser);

    var result = Assert.IsType<LongScreenshotResult>(session.GetResult());
    Assert.Equal(240 + positions[^1], result.TotalHeightPx);
    Assert.Equal(positions.Length, result.AcceptedFrames);
    using var expected = document.Clone(new Rectangle(0, 0, document.Width, result.TotalHeightPx), PixelFormat.Format32bppArgb);
    Assert.Equal(ReadPixels(expected), ReadPixels(Assert.IsAssignableFrom<BitmapSource>(result.Image)));
  }

  [Fact]
  public void Session_PreservesFixedNavigationOnlyInTheFirstViewport()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using var first = Capture(document, 0, sidebar: true);
    session.InitializeBaseline(first);
    foreach (var position in new[] { 73, 146, 219 })
    {
      using var frame = Capture(document, position, sidebar: true, counter: position / 73 + 1);
      using var previous = Capture(document, position - 73, sidebar: true, counter: position / 73);
      var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(previous), LongScreenshotFrameMatcher.Read(frame));
      Assert.True(match.FixedRightPx >= 90, $"position={position}, right={match.FixedRightPx}, left={match.FixedLeftPx}");
      Assert.Null(session.ProcessCapturedFrame(frame, isAutoScrolling: false));
      Assert.Equal(LongScreenshotRunState.Running, session.RunState);
    }
    session.FinishSession(LongScreenshotStopReason.CompletedByUser);
    var result = Assert.IsType<LongScreenshotResult>(session.GetResult());
    Assert.Equal(459, result.TotalHeightPx);

    using var expected = new Bitmap(first.Width, result.TotalHeightPx, PixelFormat.Format32bppArgb);
    using (var graphics = Graphics.FromImage(expected))
    {
      graphics.Clear(Color.White);
      using var body = document.Clone(new Rectangle(0, 0, document.Width, result.TotalHeightPx), PixelFormat.Format32bppArgb);
      graphics.DrawImageUnscaled(body, 0, 0);
      graphics.DrawImageUnscaled(first, 0, 0);
    }
    Assert.Equal(ReadPixels(expected), ReadPixels(Assert.IsAssignableFrom<BitmapSource>(result.Image)));
  }

  [Fact]
  public void Matcher_DoesNotRemoveASideColumnThatScrollsWithTheDocument()
  {
    using var document = CreateDocument(width: 420);
    using var first = Capture(document, 0);
    using var next = Capture(document, 73);
    var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(first), LongScreenshotFrameMatcher.Read(next));

    Assert.True(match.IsMatch);
    Assert.Equal(0, match.FixedRightPx);
    Assert.Equal(0, match.FixedLeftPx);
  }

  [Fact]
  public void Matcher_IgnoresChangingCountersInsideAnEstablishedSidebar_WhenTheBodyIsNarrow()
  {
    using var document = new Bitmap(300, 1600, PixelFormat.Format32bppArgb);
    using (var graphics = Graphics.FromImage(document))
    {
      graphics.Clear(Color.White);
      var random = new Random(781);
      for (var y = 0; y < document.Height; y += 5)
        graphics.FillRectangle(Brushes.Black, 8, y, random.Next(2, 12), 2);
    }
    using var first = Capture(document, 0, sidebar: true, counter: 1);
    using var next = Capture(document, 73, sidebar: true, counter: 2);

    var match = LongScreenshotFrameMatcher.Match(LongScreenshotFrameMatcher.Read(first),
      LongScreenshotFrameMatcher.Read(next), fixedRightPx: 100);

    Assert.True(match.IsMatch, $"error={match.MadPercent}");
    Assert.Equal(first.Height - 73, match.OverlapPx);
  }

  [Theory]
  [InlineData(1290, 1300, 290)]
  [InlineData(1000, 1300, 0)]
  [InlineData(1300, 1500, 100)]
  public void CaptureTiming_WaitsForScrollingToSettleFromTheLatestInput(long lastScrollAt, long pollAt, int expectedDelay)
  {
    Assert.Equal(expectedDelay, LongScreenshotSession.GetScrollSettleDelayMs(lastScrollAt, pollAt, 300));
  }

  [Fact]
  public void Session_DoesNotAppendIdenticalFramesOrAutoFinishWhileScrollingManually()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using var first = Capture(document, 0);
    using var next = Capture(document, 47);
    session.InitializeBaseline(first);
    Assert.Null(session.ProcessCapturedFrame(next, isAutoScrolling: false));
    for (var attempt = 0; attempt < 10; attempt++)
      Assert.Null(session.ProcessCapturedFrame(next, isAutoScrolling: false));

    Assert.Equal(LongScreenshotRunState.Running, session.RunState);
    Assert.Null(session.GetResult());
    session.FinishSession(LongScreenshotStopReason.CompletedByUser);
    var result = Assert.IsType<LongScreenshotResult>(session.GetResult());
    Assert.Equal(2, result.AcceptedFrames);
    Assert.Equal(287, result.TotalHeightPx);
  }

  [Fact]
  public void Session_PausesForAnUncertainMatch_AndDoesNotExitAfterRepeatedSkips()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using var first = Capture(document, 0);
    session.InitializeBaseline(first);
    LongScreenshotProgress? progress = null;
    session.ProgressChanged += update => progress = update;
    for (var attempt = 0; attempt < 7; attempt++)
    {
      session.SetAutoScroll(true);
      using var unrelated = CreateNoiseFrame(attempt);
      for (var retry = 0; retry < 2; retry++)
      {
        Assert.Null(session.ProcessCapturedFrame(unrelated, isAutoScrolling: true));
        Assert.Equal(LongScreenshotRunState.Running, session.RunState);
        Assert.True(progress?.IsAutoScrolling);
        Assert.Equal(attempt, progress!.Markers.Count(marker => marker.Status == LongScreenshotMarkerStatus.Failed));
      }
      Assert.Null(session.ProcessCapturedFrame(unrelated, isAutoScrolling: true));
      Assert.Equal(LongScreenshotRunState.PendingFix, session.RunState);
      Assert.False(progress?.IsAutoScrolling);
      Assert.Null(session.GetResult());
      Assert.True(session.SkipPendingMismatch());
    }
    Assert.Equal(LongScreenshotRunState.Running, session.RunState);
  }

  [Fact]
  public void Session_RetriesATransientAutomaticMismatch_WithoutLosingTheAcceptedBaseline()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using var first = Capture(document, 0);
    using var loading = CreateNoiseFrame(82);
    using var settled = Capture(document, 47);
    session.InitializeBaseline(first);
    session.SetAutoScroll(true);

    Assert.Null(session.ProcessCapturedFrame(loading, isAutoScrolling: true));
    Assert.Equal(LongScreenshotRunState.Running, session.RunState);
    Assert.Null(session.ProcessCapturedFrame(settled, isAutoScrolling: true));
    session.FinishSession(LongScreenshotStopReason.CompletedByUser);

    var result = Assert.IsType<LongScreenshotResult>(session.GetResult());
    Assert.Equal(2, result.AcceptedFrames);
    Assert.Equal(287, result.TotalHeightPx);
    Assert.DoesNotContain(result.Markers, marker => marker.Status == LongScreenshotMarkerStatus.Failed);
    using var expected = document.Clone(new Rectangle(0, 0, document.Width, 287), PixelFormat.Format32bppArgb);
    Assert.Equal(ReadPixels(expected), ReadPixels(Assert.IsAssignableFrom<BitmapSource>(result.Image)));
  }

  [Fact]
  public void Session_StillRequestsManualAlignmentImmediately_ForAManualScrollMismatch()
  {
    using var document = CreateDocument();
    using var session = CreateSession();
    using var first = Capture(document, 0);
    using var unrelated = CreateNoiseFrame(3);
    session.InitializeBaseline(first);

    Assert.Null(session.ProcessCapturedFrame(unrelated, isAutoScrolling: false));
    Assert.Equal(LongScreenshotRunState.PendingFix, session.RunState);
  }

  [Theory]
  [InlineData(false, 5000, false)]
  [InlineData(true, 0, false)]
  [InlineData(true, 4999, false)]
  [InlineData(true, 5000, true)]
  public void BottomDetection_RequiresAutomaticScrollingAndAConfirmedUnchangedInterval(bool autoScroll, long duration, bool stop)
  {
    Assert.Equal(stop, LongScreenshotSession.ShouldAutoStopForNoChange(8, 3, 2, autoScroll, duration));
  }

  [Theory]
  [InlineData(3, 5000, false)]
  [InlineData(6, 4999, false)]
  [InlineData(6, 5000, true)]
  public void BottomDetection_AllowsASingleViewportOnlyAfterALongerConfirmation(int count, long duration, bool stop)
  {
    Assert.Equal(stop, LongScreenshotSession.ShouldAutoStopForNoChange(count, 3, 1, true, duration));
  }

  [Fact]
  public void BottomDetection_DoesNotTreatABlankBodyAndFixedNavigationAsTheEndOfThePage()
  {
    using var document = CreateDocument(sparse: true);
    using var frame = Capture(document, 500, sidebar: true);
    var data = LongScreenshotFrameMatcher.Read(frame);

    Assert.True(LongScreenshotFrameMatcher.HasScrollableContent(data, 0, 0));
    Assert.False(LongScreenshotFrameMatcher.HasScrollableContent(data, 0, 100));
    Assert.False(LongScreenshotSession.ShouldAutoStopForNoChange(20, 3, 2, true, 30000, hasScrollableContent: false));
  }

  private static LongScreenshotSession CreateSession() => new(new Rectangle(0, 0, 300, 240), new LongScreenshotSettings());

  private static Bitmap CreateDocument(int width = 300, bool sparse = false)
  {
    var document = new Bitmap(width, 1600, PixelFormat.Format32bppArgb);
    using var graphics = Graphics.FromImage(document);
    graphics.Clear(Color.White);
    using var font = new Font("Segoe UI", 10);
    var random = new Random(1979);
    for (var row = 0; row < (sparse ? 4 : 55); row++)
    {
      var y = 20 + row * 28;
      graphics.DrawString($"Line {row:D3}: value {random.Next(100000, 999999)}", font, Brushes.Black, 8, y);
      using var brush = new SolidBrush(Color.FromArgb(30 + row * 3, 70, 120));
      graphics.FillRectangle(brush, width - 58, y + 3, 28 + row % 19, 9);
    }
    return document;
  }

  private static Bitmap Capture(Bitmap document, int top, bool sidebar = false, int counter = 1)
  {
    using var body = document.Clone(new Rectangle(0, top, document.Width, 240), PixelFormat.Format32bppArgb);
    var frame = new Bitmap(document.Width + (sidebar ? 100 : 0), 240, PixelFormat.Format32bppArgb);
    using var graphics = Graphics.FromImage(frame);
    graphics.CompositingMode = CompositingMode.SourceCopy;
    graphics.Clear(Color.White);
    graphics.DrawImageUnscaled(body, 0, 0);
    if (sidebar)
    {
      graphics.CompositingMode = CompositingMode.SourceOver;
      using var font = new Font("Segoe UI", 10);
      graphics.FillRectangle(Brushes.LightSkyBlue, document.Width + 10, 12, 2, 212);
      graphics.DrawString($"{counter} / 6034", font, Brushes.Black, document.Width + 20, 15);
      graphics.FillRectangle(Brushes.DodgerBlue, document.Width + 20, 70, 68, 25);
      graphics.DrawString("Return", font, Brushes.White, document.Width + 23, 74);
      graphics.DrawString("34 min", font, Brushes.Gray, document.Width + 20, 140);
      graphics.DrawRectangle(Pens.Gray, document.Width + 18, 190, 70, 24);
      graphics.DrawString("Replies", font, Brushes.Gray, document.Width + 22, 194);
    }
    return frame;
  }

  private static Bitmap CreateNoiseFrame(int seed)
  {
    var frame = new Bitmap(300, 240, PixelFormat.Format32bppArgb);
    var random = new Random(seed + 99);
    using var graphics = Graphics.FromImage(frame);
    graphics.Clear(Color.White);
    for (var item = 0; item < 1500; item++)
      graphics.FillRectangle(Brushes.Black, random.Next(0, 296), random.Next(0, 236), 4, 4);
    return frame;
  }

  private static byte[] ReadPixels(Bitmap bitmap)
  {
    var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    try
    {
      var pixels = new byte[data.Stride * bitmap.Height];
      Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
      return pixels;
    }
    finally { bitmap.UnlockBits(data); }
  }

  private static byte[] ReadPixels(BitmapSource bitmap)
  {
    var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
    bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
    return pixels;
  }
}
