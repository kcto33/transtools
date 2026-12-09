using System.Drawing;

namespace ScreenTranslator.Services;

internal static class LongScreenshotFrameStabilizer
{
  internal static async Task<Bitmap?> CaptureAsync(Func<Bitmap?> capture, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    Bitmap? current = capture();
    try
    {
      if (current is null)
        return null;

      var previous = LongScreenshotFrameMatcher.Read(current);
      var quietSamples = 0;
      for (var sample = 0; sample < 12; sample++)
      {
        await Task.Delay(100, ct);
        current.Dispose();
        current = capture();
        if (current is null)
          return null;

        var next = LongScreenshotFrameMatcher.Read(current);
        quietSamples = LongScreenshotFrameMatcher.CalculateDifference(previous, next) <= 1.2
          ? quietSamples + 1 : 0;
        previous = next;
        if (quietSamples >= 2)
          break;
      }

      // Animations such as avatars can keep changing indefinitely. Bound the
      // wait and let the strict overlap matcher decide whether to accept it.
      var result = current;
      current = null;
      return result;
    }
    finally
    {
      current?.Dispose();
    }
  }
}
