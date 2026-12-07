using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScreenTranslator.Services;
using WinRect = System.Drawing.Rectangle;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace ScreenTranslator.Windows;

public sealed partial class ScreenshotOverlayWindow
{
  private sealed record LookupSelection(Rect Bounds, WinRect Region, WpfRectangle Outline);

  private readonly List<LookupSelection> _lookupSelections = [];
  private TaskCompletionSource<IReadOnlyList<LookupScreenshot>>? _lookupResult;
  private IReadOnlyList<LookupScreenshot> _lookupOutput = [];

  internal async Task<IReadOnlyList<LookupScreenshot>> SelectForLookupAsync(CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    var result = new TaskCompletionSource<IReadOnlyList<LookupScreenshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
    _lookupResult = result;
    OverlayHintText.SetResourceReference(TextBlock.TextProperty, "Lookup_OverlayHint");
    using var registration = ct.Register(() =>
    {
      Dispatcher.BeginInvoke(new Action(() =>
      {
        if (!_isClosed)
          Close();
      }));
    });

    Show();
    Activate();
    var selection = await result.Task;
    ct.ThrowIfCancellationRequested();
    return selection;
  }

  protected override void OnPreviewKeyUp(WpfKeyEventArgs e)
  {
    base.OnPreviewKeyUp(e);
    if (_lookupResult is null || _isSelecting || _lookupSelections.Count == 0 ||
        e.Key is not (Key.LeftShift or Key.RightShift) || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
      return;

    e.Handled = true;
    SubmitLookupSelection();
  }

  private void AddLookupSelection(Rect bounds, WinRect region)
  {
    var outline = new WpfRectangle
    {
      Stroke = SelectionRect.Stroke,
      StrokeThickness = SelectionRect.StrokeThickness,
      IsHitTestVisible = false,
      Width = bounds.Width,
      Height = bounds.Height,
    };
    Canvas.SetLeft(outline, bounds.Left);
    Canvas.SetTop(outline, bounds.Top);
    SelectionCanvas.Children.Add(outline);
    _lookupSelections.Add(new LookupSelection(bounds, region, outline));

    if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
    {
      SubmitLookupSelection();
      return;
    }

    SelectionRect.Visibility = Visibility.Collapsed;
    SizeIndicator.Visibility = Visibility.Collapsed;
    OverlayHintText.SetResourceReference(TextBlock.TextProperty, "Lookup_OverlayAdding");
    OverlayHint.Visibility = Visibility.Visible;
    UpdateDarkOverlay(null);
  }

  private Geometry GetLookupSelectionGeometry(Rect? currentSelection)
  {
    var selected = new GeometryGroup { FillRule = FillRule.Nonzero };
    foreach (var item in _lookupSelections)
      selected.Children.Add(new RectangleGeometry(item.Bounds));
    if (currentSelection is { Width: > 0, Height: > 0 } rect)
      selected.Children.Add(new RectangleGeometry(rect));
    return selected;
  }

  private void HandleLookupSelectionKey(WpfKeyEventArgs e)
  {
    switch (e.Key)
    {
      case Key.Escape:
        e.Handled = true;
        Close();
        break;
      case Key.Enter when !_isSelecting && _lookupSelections.Count > 0:
        e.Handled = true;
        SubmitLookupSelection();
        break;
      case Key.Back when !_isSelecting && _lookupSelections.Count > 0:
        e.Handled = true;
        SelectionCanvas.Children.Remove(_lookupSelections[^1].Outline);
        _lookupSelections.RemoveAt(_lookupSelections.Count - 1);
        if (_lookupSelections.Count == 0)
          OverlayHintText.SetResourceReference(TextBlock.TextProperty, "Lookup_OverlayHint");
        UpdateDarkOverlay(null);
        break;
    }
  }

  private void SubmitLookupSelection()
  {
    var screenshots = new List<LookupScreenshot>(_lookupSelections.Count);
    foreach (var item in _lookupSelections)
    {
      if (CropSelection(item.Region) is { } image)
        screenshots.Add(new LookupScreenshot(item.Region, image));
    }

    _lookupOutput = screenshots;
    Close();
  }
}
