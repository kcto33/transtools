using System.Drawing;
using ScreenTranslator.Interop;

namespace ScreenTranslator.Services;

internal sealed class LongScreenshotScrollInput
{
  internal sealed record Target(IntPtr Window, IntPtr Root, uint ProcessId);

  private readonly Func<Point, Target?> _resolve;
  private readonly Func<IntPtr, int, IntPtr, IntPtr, bool> _post;
  private Target? _boundTarget;

  internal LongScreenshotScrollInput(Func<Point, Target?>? resolve = null,
    Func<IntPtr, int, IntPtr, IntPtr, bool>? post = null)
  {
    _resolve = resolve ?? FindTarget;
    _post = post ?? NativeMethods.PostMessage;
  }

  internal void Bind(Rectangle region)
  {
    // Bind while capture overlays are hidden. Later input stays with this
    // application even when the user moves the pointer or changes focus.
    _boundTarget ??= _resolve(Center(region));
  }

  internal bool TryScroll(Rectangle region, int wheelDelta)
  {
    if (wheelDelta <= 0 || region.Width <= 1 || region.Height <= 1)
      return false;

    var center = Center(region);
    var target = _resolve(center);
    if (target is null || (_boundTarget is { } bound &&
      (target.Root != bound.Root || target.ProcessId != bound.ProcessId)))
      return false;

    _boundTarget ??= target;
    // WM_MOUSEWHEEL uses signed screen coordinates and a signed high word for
    // the wheel delta. No keyboard modifiers or physical mouse input are sent.
    var wParam = new IntPtr(unchecked((int)((uint)(ushort)(short)-wheelDelta << 16)));
    var lParam = new IntPtr(unchecked((int)((uint)(ushort)(short)center.X | ((uint)(ushort)(short)center.Y << 16))));
    return _post(target.Window, NativeMethods.WM_MOUSEWHEEL, wParam, lParam);
  }

  private static Point Center(Rectangle region) => new(region.X + region.Width / 2, region.Y + region.Height / 2);

  private static Target? FindTarget(Point center)
  {
    var point = new NativeMethods.POINT { X = center.X, Y = center.Y };
    var hit = NativeMethods.GetWindowFromPoint(point);
    var root = NativeMethods.GetAncestor(hit, 2); // GA_ROOT
    if (root == IntPtr.Zero)
      return null;

    // The selection frame may be above the page. Skip our own windows without
    // hiding, activating, clicking, or moving the pointer to the target.
    for (var visited = 0; root != IntPtr.Zero && visited < 128; visited++, root = NativeMethods.GetWindow(root, 2)) // GW_HWNDNEXT
    {
      NativeMethods.GetWindowThreadProcessId(root, out var processId);
      if (processId == 0 || processId == (uint)Environment.ProcessId || !NativeMethods.IsWindowVisible(root) ||
        !NativeMethods.GetWindowRect(root, out var bounds) || center.X < bounds.Left || center.X >= bounds.Right ||
        center.Y < bounds.Top || center.Y >= bounds.Bottom)
        continue;

      var child = root;
      for (var depth = 0; depth < 16; depth++)
      {
        var clientPoint = point;
        if (!NativeMethods.ScreenToClient(child, ref clientPoint))
          break;
        var next = NativeMethods.ChildWindowFromPointEx(child, clientPoint, 7); // Skip hidden/disabled/transparent windows.
        if (next == IntPtr.Zero || next == child)
          break;
        child = next;
      }
      return new Target(child, root, processId);
    }
    return null;
  }
}
