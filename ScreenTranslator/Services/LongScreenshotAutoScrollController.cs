namespace ScreenTranslator.Services;

internal sealed class LongScreenshotAutoScrollController
{
  private readonly int _maximumWheelDelta;
  private int _wheelDelta;

  internal LongScreenshotAutoScrollController(int maximumWheelNotches)
  {
    _maximumWheelDelta = Math.Clamp(maximumWheelNotches, 1, 12) * 120;
  }

  internal void Reset() => _wheelDelta = 0;

  internal int GetWheelDelta(int frameHeight)
  {
    // Wheel units are not screen pixels. Windows/browser settings can turn a
    // single notch into several hundred pixels, so first measure a small step.
    if (_wheelDelta == 0)
      _wheelDelta = Math.Clamp(frameHeight / 20, 1, 30);
    return _wheelDelta;
  }

  internal void ObserveAcceptedScroll(int frameHeight, int shiftPx)
  {
    if (_wheelDelta == 0 || shiftPx <= 0 || frameHeight <= 0)
      return;

    // Retain about two thirds of each frame for matching. Increase gradually:
    // a short move at the bottom or during lazy loading must not cause a jump.
    var desiredDelta = _wheelDelta * (frameHeight * 0.35 / shiftPx);
    var growthLimit = _wheelDelta + Math.Max(1, _wheelDelta / 2);
    _wheelDelta = Math.Clamp((int)Math.Round(Math.Min(desiredDelta, growthLimit)), 1, _maximumWheelDelta);
  }
}
