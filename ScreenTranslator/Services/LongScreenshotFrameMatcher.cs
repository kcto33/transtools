using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenTranslator.Services;

internal static class LongScreenshotFrameMatcher
{
  internal sealed record Frame(int PixelWidth, int Width, int Height, int StrideX, byte[] Gray, byte[] Edges);
  internal sealed record MatchResult(bool IsMatch, int OverlapPx, double MadPercent, int FixedLeftPx = 0, int FixedRightPx = 0,
    bool UsedTailAnchor = false, int TrimPreviousBottomPx = 0);
  private readonly record struct Score(double Error, int Features);

  internal static Frame Read(Bitmap bitmap)
  {
    // Sample horizontally, but retain every row so seams can be aligned to one pixel.
    var strideX = Math.Max(1, (bitmap.Width + 191) / 192);
    var width = (bitmap.Width + strideX - 1) / strideX;
    var gray = new byte[width * bitmap.Height];
    var edges = new byte[gray.Length];
    var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    try
    {
      var rowBytes = Math.Abs(data.Stride);
      var raw = new byte[rowBytes * bitmap.Height];
      Marshal.Copy(data.Scan0, raw, 0, raw.Length);
      for (var y = 0; y < bitmap.Height; y++)
      {
        var sourceRow = data.Stride > 0 ? y * rowBytes : (bitmap.Height - 1 - y) * rowBytes;
        for (var x = 0; x < width; x++)
        {
          var source = sourceRow + Math.Min(bitmap.Width - 1, x * strideX) * 4;
          gray[y * width + x] = (byte)((77 * raw[source + 2] + 150 * raw[source + 1] + 29 * raw[source]) >> 8);
        }
      }
    }
    finally { bitmap.UnlockBits(data); }

    for (var y = 0; y < bitmap.Height; y++)
    {
      for (var x = 0; x < width; x++)
      {
        var index = y * width + x;
        var horizontal = x == 0 ? 0 : Math.Abs(gray[index] - gray[index - 1]);
        var vertical = y == 0 ? 0 : Math.Abs(gray[index] - gray[index - width]);
        edges[index] = (byte)Math.Min(255, horizontal + vertical);
      }
    }
    return new Frame(bitmap.Width, width, bitmap.Height, strideX, gray, edges);
  }

  internal static double CalculateDifference(Frame previous, Frame current)
  {
    if (!SameSize(previous, current))
      return 100;

    var score = Compare(previous, current, 0, null, 1, 1);
    if (score.Features > 0)
      return score.Error;

    long difference = 0;
    for (var index = 0; index < previous.Gray.Length; index++)
      difference += Math.Abs(previous.Gray[index] - current.Gray[index]);
    return difference * 100.0 / (previous.Gray.Length * 255.0);
  }

  internal static MatchResult Match(Frame previous, Frame current, CancellationToken ct = default,
    int fixedLeftPx = 0, int fixedRightPx = 0)
  {
    ct.ThrowIfCancellationRequested();
    if (!SameSize(previous, current))
      return new MatchResult(false, 0, 100);

    var (stationary, hasFeatures) = FindStationaryColumns(previous, current);
    var ignored = (bool[])stationary.Clone();
    for (var x = 0; x < current.Width; x++)
    {
      // Counters and timestamps may change inside an already confirmed fixed
      // sidebar. They must not outweigh a narrow or sparse scrolling document.
      if (x * current.StrideX < fixedLeftPx || x * current.StrideX >= current.PixelWidth - fixedRightPx)
        ignored[x] = true;
    }
    var maxShift = current.Height - Math.Max(32, (int)(current.Height * 0.2));
    var candidates = new List<(int Shift, double Error)>();
    for (var shift = 1; shift <= maxShift; shift++)
    {
      if (shift % 32 == 0) ct.ThrowIfCancellationRequested();
      var score = Compare(previous, current, shift, ignored, 4, 2);
      if (score.Features >= 16)
        candidates.Add((shift, score.Error));
    }

    var refined = candidates.OrderBy(candidate => candidate.Error).ThenBy(candidate => candidate.Shift).Take(12)
      .SelectMany(candidate => new[] { candidate.Shift - 1, candidate.Shift, candidate.Shift + 1 })
      .Where(shift => shift >= 1 && shift <= maxShift).Distinct()
      .Select(shift => (Shift: shift, Score: Compare(previous, current, shift, ignored, 1, 1)))
      .Where(candidate => candidate.Score.Features >= 48)
      .OrderBy(candidate => candidate.Score.Error).ThenBy(candidate => candidate.Shift).ToArray();
    if (refined.Length == 0)
      return new MatchResult(false, 0, 100);

    var best = refined[0];
    var ambiguous = refined.Any(candidate => Math.Abs(candidate.Shift - best.Shift) > 3 &&
      candidate.Score.Error <= best.Score.Error + 0.15);
    var tail = best.Score.Error > 1.5 || ambiguous ? MatchTail(previous, current, ignored, maxShift, ct) : null;
    var useTail = tail is not null;
    var trimBottom = 0;
    if (useTail)
    {
      best = (tail!.Value.Shift, tail.Value.Score);
      trimBottom = tail.Value.Trim;
    }
    else if (best.Score.Error > 6.0 || ambiguous)
      return new MatchResult(false, current.Height - best.Shift, best.Score.Error);

    // A one-pixel scroll can leave tall letter stems looking stationary.
    var left = best.Shift < 24 ? 0 : FindFixedEdge(stationary, hasFeatures, previous, current, best.Shift, fromRight: false);
    var right = best.Shift < 24 ? 0 : FindFixedEdge(stationary, hasFeatures, previous, current, best.Shift, fromRight: true);
    return new MatchResult(true, current.Height - best.Shift - trimBottom, best.Score.Error, left, right, useTail, trimBottom);
  }

  private static (int Shift, Score Score, int Trim)? MatchTail(Frame previous, Frame current, bool[] ignored, int maxShift, CancellationToken ct)
  {
    // Loaded/read posts can change height above the join. Anchor the bottom of
    // the already accepted frame, which is exactly where new pixels are added.
    const int tailRows = 80;
    var anchorIgnored = (bool[])ignored.Clone();
    for (var x = 0; x < anchorIgnored.Length; x++)
    {
      // Avatars and marginal post controls can animate or move independently
      // of the paragraph being joined. Require an interior content anchor.
      if (x < current.Width * 0.06 || x > current.Width * 0.75)
        anchorIgnored[x] = true;
    }
    for (var trim = 0; trim <= Math.Min(240, current.Height / 3); trim += 32)
    {
      var end = current.Height - trim;
      var start = Math.Max(1, end - tailRows);
      if (!HasDistinctiveAnchor(previous, anchorIgnored, start, end))
        continue;
      var shiftLimit = Math.Min(maxShift, end - Math.Max(32, (int)(current.Height * 0.2)));
      var candidates = new List<(int Shift, double Error)>();
      for (var shift = 1; shift <= shiftLimit; shift++)
      {
        if (shift % 32 == 0) ct.ThrowIfCancellationRequested();
        var score = CompareRange(previous, current, shift, anchorIgnored, 2, 2, Math.Max(1, start - shift), end - shift);
        if (score.Features >= 24)
          candidates.Add((shift, score.Error));
      }
      var refined = candidates.OrderBy(candidate => candidate.Error).ThenBy(candidate => candidate.Shift).Take(12)
        .SelectMany(candidate => new[] { candidate.Shift - 1, candidate.Shift, candidate.Shift + 1 })
        .Where(shift => shift >= 1 && shift <= shiftLimit).Distinct()
        .Select(shift => (Shift: shift, Score: CompareRange(previous, current, shift, anchorIgnored, 1, 1,
          Math.Max(1, start - shift), end - shift)))
        .Where(candidate => candidate.Score.Features >= 80)
        .OrderBy(candidate => candidate.Score.Error).ThenBy(candidate => candidate.Shift).ToArray();
      if (refined.Length == 0 || refined[0].Score.Error > 1.5)
        continue;
      var best = refined[0];
      if (!refined.Any(candidate => Math.Abs(candidate.Shift - best.Shift) > 3 &&
        candidate.Score.Error <= best.Score.Error + 0.3))
        return (best.Shift, best.Score, trim);
    }
    return null;
  }

  private static bool HasDistinctiveAnchor(Frame frame, bool[] ignored, int start, int end)
  {
    // A line of content has many consecutive feature columns. Scattered like/
    // reply icons alone must never identify the stitch position.
    var run = 0;
    for (var x = 1; x < frame.Width; x++)
    {
      var hasFeature = false;
      if (!ignored[x])
        for (var y = start; y < end && !hasFeature; y++)
          hasFeature = frame.Edges[y * frame.Width + x] >= 12;
      run = hasFeature ? run + 1 : 0;
      if (run >= 12)
        return true;
    }
    return false;
  }

  internal static bool HasScrollableContent(Frame frame, int fixedLeftPx, int fixedRightPx)
  {
    var left = Math.Max(1, (fixedLeftPx + frame.StrideX - 1) / frame.StrideX);
    var right = Math.Min(frame.Width, (frame.PixelWidth - fixedRightPx) / frame.StrideX);
    var informativeRows = 0;
    for (var y = 1; y < frame.Height; y++)
    {
      var rowFeatures = 0;
      for (var x = left; x < right; x++)
      {
        var index = y * frame.Width + x;
        if (Math.Abs(frame.Gray[index] - frame.Gray[index - frame.Width]) >= 12)
          rowFeatures++;
      }
      if (rowFeatures >= 2 && ++informativeRows >= 8)
        return true;
    }
    return false;
  }

  internal static void RemoveRepeatedSidebars(Bitmap segment, Bitmap frame, int fixedLeftPx, int fixedRightPx)
  {
    using var graphics = Graphics.FromImage(segment);
    if (fixedLeftPx > 0)
    {
      var area = new Rectangle(0, 0, Math.Min(frame.Width, fixedLeftPx), frame.Height);
      using var brush = new SolidBrush(FindBackground(frame, area));
      graphics.FillRectangle(brush, 0, 0, area.Width, segment.Height);
    }
    if (fixedRightPx > 0)
    {
      var width = Math.Min(frame.Width, fixedRightPx);
      var area = new Rectangle(frame.Width - width, 0, width, frame.Height);
      using var brush = new SolidBrush(FindBackground(frame, area));
      graphics.FillRectangle(brush, area.X, 0, area.Width, segment.Height);
    }
  }

  private static bool SameSize(Frame previous, Frame current) =>
    previous.PixelWidth == current.PixelWidth && previous.Width == current.Width && previous.Height == current.Height;

  private static Score Compare(Frame previous, Frame current, int shift, bool[]? ignored, int rowStep, int columnStep)
    => CompareRange(previous, current, shift, ignored, rowStep, columnStep, 1);

  private static Score CompareRange(Frame previous, Frame current, int shift, bool[]? ignored, int rowStep, int columnStep, int firstRow, int? lastRow = null)
  {
    long difference = 0;
    long weightSum = 0;
    var features = 0;
    for (var y = firstRow; y < (lastRow ?? current.Height - shift); y += rowStep)
    {
      var previousRow = (y + shift) * previous.Width;
      var currentRow = y * current.Width;
      for (var x = 1; x < current.Width; x += columnStep)
      {
        if (ignored is not null && ignored[x])
          continue;

        var previousIndex = previousRow + x;
        var currentIndex = currentRow + x;
        var weight = Math.Max(previous.Edges[previousIndex], current.Edges[currentIndex]);
        if (weight < 12)
          continue;

        difference += (long)weight * Math.Abs(previous.Gray[previousIndex] - current.Gray[currentIndex]);
        weightSum += weight;
        features++;
      }
    }
    return new Score(weightSum == 0 ? 100 : difference * 100.0 / (weightSum * 255.0), features);
  }

  private static (bool[] Stationary, bool[] HasFeatures) FindStationaryColumns(Frame previous, Frame current)
  {
    var stationary = new bool[current.Width];
    var hasFeatures = new bool[current.Width];
    for (var x = 0; x < current.Width; x++)
    {
      var features = 0;
      var matching = 0;
      for (var y = 1; y < current.Height; y++)
      {
        var index = y * current.Width + x;
        if (Math.Max(previous.Edges[index], current.Edges[index]) < 12)
          continue;
        features++;
        if (Math.Abs(previous.Gray[index] - current.Gray[index]) <= 6 &&
            Math.Abs(previous.Edges[index] - current.Edges[index]) <= 12)
          matching++;
      }
      hasFeatures[x] = features >= 8;
      stationary[x] = features >= 8 && matching >= features * 0.94;
    }
    return (stationary, hasFeatures);
  }

  private static int FindFixedEdge(bool[] stationary, bool[] hasFeatures, Frame previous, Frame frame, int shift, bool fromRight)
  {
    var columns = 0;
    var stationaryColumns = 0;
    var lastStationaryOffset = -1;
    var changingColumns = 0;
    for (var offset = 0; offset < frame.Width * 0.4; offset++)
    {
      var x = fromRight ? frame.Width - 1 - offset : offset;
      var fixedColumn = stationary[x];
      if (!fixedColumn && hasFeatures[x] && stationaryColumns >= 3)
        fixedColumn = HasStationaryFeatures(previous, frame, x) && !ColumnFollowsDocument(previous, frame, x, shift);
      if (hasFeatures[x] && !fixedColumn)
      {
        // A changing page counter must not split an otherwise fixed sidebar.
        changingColumns++;
        if (changingColumns * frame.StrideX > 24)
          break;
        continue;
      }
      changingColumns = 0;
      if (fixedColumn)
      {
        // Repeated text prefixes can match both positions; only viewport-fixed
        // content disagrees with the established document scroll displacement.
        if (ColumnShiftError(previous, frame, x, shift) > 3.0)
        {
          stationaryColumns++;
          lastStationaryOffset = offset;
        }
        else if (IsSolidVerticalEdge(frame, x))
        {
          lastStationaryOffset = offset;
        }
      }
      columns++;
    }
    return stationaryColumns >= 3 && columns * frame.StrideX >= 24
      ? Math.Min(frame.PixelWidth, (lastStationaryOffset + 3) * frame.StrideX + 4)
      : 0;
  }

  private static bool HasStationaryFeatures(Frame previous, Frame current, int x)
  {
    var matching = 0;
    for (var y = 1; y < current.Height; y++)
    {
      var index = y * current.Width + x;
      if (Math.Min(previous.Edges[index], current.Edges[index]) >= 12 &&
        Math.Abs(previous.Gray[index] - current.Gray[index]) <= 6 &&
        Math.Abs(previous.Edges[index] - current.Edges[index]) <= 12 && ++matching >= 8)
        return true;
    }
    return false;
  }

  private static bool ColumnFollowsDocument(Frame previous, Frame current, int x, int shift)
  {
    for (var candidate = Math.Max(1, shift - 12); candidate <= Math.Min(current.Height - 2, shift + 12); candidate++)
      if (ColumnShiftError(previous, current, x, candidate) <= 3)
        return true;
    return false;
  }

  private static bool IsSolidVerticalEdge(Frame frame, int x)
  {
    var edgeRows = 0;
    for (var y = 1; y < frame.Height; y++)
    {
      var index = y * frame.Width + x;
      if (frame.Edges[index] >= 12 && Math.Abs(frame.Gray[index] - frame.Gray[x]) <= 6)
        edgeRows++;
    }
    return edgeRows >= frame.Height * 0.8;
  }

  private static double ColumnShiftError(Frame previous, Frame current, int x, int shift)
  {
    long difference = 0;
    long weightSum = 0;
    for (var y = 1; y < current.Height - shift; y++)
    {
      var previousIndex = (y + shift) * previous.Width + x;
      var currentIndex = y * current.Width + x;
      var weight = Math.Max(previous.Edges[previousIndex], current.Edges[currentIndex]);
      if (weight < 12) continue;
      difference += (long)weight * Math.Abs(previous.Gray[previousIndex] - current.Gray[currentIndex]);
      weightSum += weight;
    }
    return weightSum == 0 ? 0 : difference * 100.0 / (weightSum * 255.0);
  }

  private static Color FindBackground(Bitmap frame, Rectangle area)
  {
    var colors = new Dictionary<int, int>();
    for (var y = 0; y < area.Height; y += 8)
    {
      for (var x = area.Left; x < area.Right; x += 4)
      {
        var color = frame.GetPixel(x, y).ToArgb();
        colors[color] = colors.GetValueOrDefault(color) + 1;
      }
    }
    return Color.FromArgb(colors.OrderByDescending(pair => pair.Value).First().Key);
  }
}
