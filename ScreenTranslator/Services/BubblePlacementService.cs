using System.Drawing;

namespace ScreenTranslator.Services;

public static class BubblePlacementService
{
  public static Point Place(Rectangle selectionPx, Size bubbleSizePx, Rectangle workingAreaPx, int marginPx = 8, int padPx = 8)
  {
    int w = bubbleSizePx.Width;
    int h = bubbleSizePx.Height;

    bool FitsTop(int x, int y) => y + h <= selectionPx.Top - marginPx;
    bool FitsBottom(int x, int y) => y >= selectionPx.Bottom + marginPx;
    bool FitsRight(int x, int y) => x >= selectionPx.Right + marginPx;
    bool FitsLeft(int x, int y) => x + w <= selectionPx.Left - marginPx;

    int minX = workingAreaPx.Left + padPx;
    int maxX = Math.Max(minX, workingAreaPx.Right - padPx - w);
    int minY = workingAreaPx.Top + padPx;
    int maxY = Math.Max(minY, workingAreaPx.Bottom - padPx - h);

    int ClampX(int x) => Math.Clamp(x, minX, maxX);
    int ClampY(int y) => Math.Clamp(y, minY, maxY);

    // 1) Above (preferred)
    {
      int x = ClampX(selectionPx.Left);
      int y = selectionPx.Top - marginPx - h;
      if (FitsTop(x, y) && minY <= y)
        return new Point(x, y);
    }

    // 2) Right side
    {
      int x = ClampX(selectionPx.Right + marginPx);
      int y = ClampY(selectionPx.Top - h);
      if (FitsRight(x, y))
        return new Point(x, y);
    }

    // 3) Left side
    {
      int x = ClampX(selectionPx.Left - marginPx - w);
      int y = ClampY(selectionPx.Top - h);
      if (FitsLeft(x, y))
        return new Point(x, y);
    }

    // 4) Below (last resort, still non-overlapping)
    {
      int x = ClampX(selectionPx.Left);
      int y = ClampY(selectionPx.Bottom + marginPx);
      if (FitsBottom(x, y))
        return new Point(x, y);
    }

    // If nothing fits, keep it inside the working area while minimizing overlap.
    return new Point(ClampX(selectionPx.Left), ClampY(selectionPx.Top - h));
  }
}
