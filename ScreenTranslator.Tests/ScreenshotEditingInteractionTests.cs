using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using WinRect = System.Drawing.Rectangle;

namespace ScreenTranslator.Tests;

public sealed class ScreenshotEditingInteractionTests
{
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void UndoCommand_Uses_CtrlZ_And_Undoes_In_Order_From_Toolbar_Focus(bool freeform)
  {
    WpfTestThread.Run(() =>
    {
      var window = CreateWindow(freeform);
      try
      {
        var session = CreateSession();
        SetField(window, "_annotationSession", session);
        SetField(window, "_isEditMode", true);
        var binding = Assert.Single(window.InputBindings.OfType<KeyBinding>());
        Assert.Equal(Key.Z, binding.Key);
        Assert.Equal(ModifierKeys.Control, binding.Modifiers);
        Assert.Same(ApplicationCommands.Undo, binding.Command);
        var toolbarButton = (Button)window.FindName("BtnBrush");

        SetField(window, "_isAnnotating", true);
        Assert.False(ApplicationCommands.Undo.CanExecute(null, toolbarButton));
        SetField(window, "_isAnnotating", false);
        Assert.True(ApplicationCommands.Undo.CanExecute(null, toolbarButton));
        ApplicationCommands.Undo.Execute(null, toolbarButton);

        Assert.IsType<RectangleAnnotationOperation>(Assert.Single(session.Operations));
        ApplicationCommands.Undo.Execute(null, toolbarButton);
        Assert.Empty(session.Operations);
        Assert.False(ApplicationCommands.Undo.CanExecute(null, toolbarButton));
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void UndoCommand_In_TextBox_Undoes_Text_Without_Removing_Annotations(bool freeform)
  {
    WpfTestThread.Run(() =>
    {
      var window = CreateWindow(freeform);
      try
      {
        var session = CreateSession();
        SetField(window, "_annotationSession", session);
        SetField(window, "_isEditMode", true);
        var textBox = (TextBox)window.FindName("AnnotationTextBox");
        textBox.Visibility = Visibility.Visible;
        textBox.ApplyTemplate();
        textBox.BeginChange();
        textBox.SelectedText = "Draft";
        textBox.EndChange();
        Assert.True(textBox.CanUndo);

        ApplicationCommands.Undo.Execute(null, textBox);

        Assert.Equal(string.Empty, textBox.Text);
        Assert.Equal(2, session.Operations.Count);
        Assert.False(ApplicationCommands.Undo.CanExecute(null, textBox));
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Fact]
  public void Resize_Preserves_Annotations_After_MouseUp_And_Restores_Cropped_Parts_When_Expanded()
  {
    WpfTestThread.Run(() =>
    {
      var window = CreateRectangleWindow();
      try
      {
        var session = GetSession(window);
        session.CommitRectangle(new Rect(30, 30, 40, 20), Colors.Red, 3);
        session.SetAnnotationColor(Colors.Yellow);
        session.SetAnnotationSize(8);
        session.SetActiveTool(ScreenshotAnnotationTool.Rectangle);
        var original = GetOutputPixels(window);

        AdjustSelection(window, ScreenshotOverlayWindow.SelectionAdjustmentKind.ResizeTopLeft, new Point(100, 80), new Point(140, 120));

        Assert.Same(session, GetSession(window));
        Assert.Equal(new Size(120, 80), session.CanvasSize);
        Assert.Equal(new Rect(-10, -10, 40, 20), Assert.IsType<RectangleAnnotationOperation>(Assert.Single(session.Operations)).Bounds);
        Assert.False(session.EditMask.FillContains(new Point(-10, -10)));

        AdjustSelection(window, ScreenshotOverlayWindow.SelectionAdjustmentKind.ResizeTopLeft, new Point(140, 120), new Point(100, 80));

        Assert.Equal(original, GetOutputPixels(window));
        Assert.Equal(new Rect(30, 30, 40, 20), Assert.IsType<RectangleAnnotationOperation>(Assert.Single(session.Operations)).Bounds);
        Assert.Equal(Colors.Yellow, session.CurrentColor);
        Assert.Equal(8, session.CurrentSize);
        Assert.Equal(ScreenshotAnnotationTool.Rectangle, session.ActiveTool);
        Assert.True(ApplicationCommands.Undo.CanExecute(null, window));
        ApplicationCommands.Undo.Execute(null, window);
        Assert.Empty(session.Operations);
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Fact]
  public void Move_Keeps_Size_And_Local_Annotations_And_Clamps_To_Overlay()
  {
    WpfTestThread.Run(() =>
    {
      var window = CreateRectangleWindow();
      try
      {
        var session = GetSession(window);
        session.CommitRectangle(new Rect(30, 30, 40, 20), Colors.Red, 3);
        ((Button)window.FindName("BtnMove")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ScreenshotAnnotationTool.None, session.ActiveTool);

        AdjustSelection(window, ScreenshotOverlayWindow.SelectionAdjustmentKind.Move, new Point(180, 140), new Point(800, 800));

        Assert.Same(session, GetSession(window));
        Assert.Equal(new WinRect(240, 120, 160, 120), GetField<WinRect>(window, "_selectedRegion"));
        Assert.Equal(new Size(160, 120), session.CanvasSize);
        Assert.Equal(new Rect(30, 30, 40, 20), Assert.IsType<RectangleAnnotationOperation>(Assert.Single(session.Operations)).Bounds);
        Assert.Equal(ScreenshotAnnotationTool.None, session.ActiveTool);
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Fact]
  public void ToolbarButtons_AreNotFocusable_And_ContextualStyleBarTogglesCleanly()
  {
    WpfTestThread.Run(() =>
    {
      var window = CreateRectangleWindow();
      try
      {
        var session = GetSession(window);
        var btnBrush = (Button)window.FindName("BtnBrush");
        var btnMosaic = (Button)window.FindName("BtnMosaic");
        var btnCopy = (Button)window.FindName("BtnCopy");
        var styleBar = (FrameworkElement)window.FindName("AnnotationStyleBar");
        var colorPanel = (FrameworkElement)window.FindName("AnnotationColorPanel");

        Assert.False(btnBrush.Focusable);
        Assert.False(btnMosaic.Focusable);
        Assert.False(btnCopy.Focusable);
        Assert.Equal(ScreenshotAnnotationTool.None, session.ActiveTool);
        Assert.Equal(Visibility.Collapsed, styleBar.Visibility);

        // Clicking Brush arms Brush and opens style bar with colors
        btnBrush.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ScreenshotAnnotationTool.Brush, session.ActiveTool);
        Assert.Equal(Visibility.Visible, styleBar.Visibility);
        Assert.Equal(Visibility.Visible, colorPanel.Visibility);

        // Clicking Mosaic switches to Mosaic and hides color swatches
        btnMosaic.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ScreenshotAnnotationTool.Mosaic, session.ActiveTool);
        Assert.Equal(Visibility.Visible, styleBar.Visibility);
        Assert.Equal(Visibility.Collapsed, colorPanel.Visibility);

        // Clicking Mosaic again toggles off back to Select/Move and folds style bar
        btnMosaic.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ScreenshotAnnotationTool.None, session.ActiveTool);
        Assert.Equal(Visibility.Collapsed, styleBar.Visibility);
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Fact]
  public void OcrResultPanel_DisplaysSelectableText_SwitchesCopyMode_AndClosesWithoutClosingScreenshot()
  {
    WpfTestThread.Run(() =>
    {
      var window = CreateRectangleWindow();
      try
      {
        var panel = Assert.IsType<Border>(window.FindName("OcrResultPanel"));
        var textBox = Assert.IsType<TextBox>(window.FindName("OcrResultTextBox"));
        var copyButton = Assert.IsType<Button>(window.FindName("BtnOcrCopy"));
        var copyButtonText = Assert.IsType<TextBlock>(window.FindName("BtnOcrCopyText"));
        var closeButton = Assert.IsType<Button>(window.FindName("BtnOcrClose"));
        var statsBadge = Assert.IsType<Border>(window.FindName("OcrStatsBadge"));

        Assert.Equal(Visibility.Collapsed, panel.Visibility);

        window.ShowOcrResultForTesting("Hello OCR\nSecond line");

        Assert.Equal(Visibility.Visible, panel.Visibility);
        Assert.Equal("Hello OCR\nSecond line", textBox.Text);
        Assert.True(copyButton.IsEnabled);
        Assert.Equal(Visibility.Visible, statsBadge.Visibility);
        var copyAllLabel = copyButtonText.Text;

        textBox.Select(0, 5);
        Assert.NotEqual(copyAllLabel, copyButtonText.Text);

        textBox.Select(0, 0);
        Assert.Equal(copyAllLabel, copyButtonText.Text);

        // Closing OCR panel keeps screenshot overlay open and preserves edit mode
        closeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        Assert.False(GetField<bool>(window, "_isClosed"));
        Assert.True(GetField<bool>(window, "_isEditMode"));
      }
      finally
      {
        window.Close();
      }
    });
  }

  [Fact]
  public void CalculateOcrPanelPosition_PlacesRightOfSelection_AndFallsBackLeftWhenConstrained()
  {
    var overlay = new Size(1280, 720);
    var panel = new Size(348, 220);

    var rightPos = ScreenshotOverlayWindow.CalculateOcrPanelPosition(new Rect(100, 120, 300, 200), panel, overlay);
    Assert.Equal(412, rightPos.X);
    Assert.Equal(120, rightPos.Y);

    var leftPos = ScreenshotOverlayWindow.CalculateOcrPanelPosition(new Rect(880, 120, 340, 200), panel, overlay);
    Assert.Equal(880 - 12 - 348, leftPos.X);
    Assert.Equal(120, leftPos.Y);
  }

  private static Window CreateWindow(bool freeform)
  {
    return freeform
      ? new FreeformScreenshotWindow(new AppSettings(), (_, _, _, _) => { })
      : new ScreenshotOverlayWindow(new AppSettings(), (_, _, _, _) => { });
  }

  private static ScreenshotAnnotationSession CreateSession()
  {
    var session = new ScreenshotAnnotationSession(new Size(160, 120), new RectangleGeometry(new Rect(0, 0, 160, 120)));
    session.CommitRectangle(new Rect(30, 30, 40, 20), Colors.Red, 3);
    session.CommitText(new Point(80, 40), "Label", Colors.White, 18);
    return session;
  }

  private static ScreenshotOverlayWindow CreateRectangleWindow()
  {
    var image = new WriteableBitmap(400, 240, 96, 96, PixelFormats.Bgra32, null);
    var window = new ScreenshotOverlayWindow(new AppSettings(), (_, _, _, _) => { }, initialCapturedScreen: image)
    {
      Width = 400,
      Height = 240
    };
    SetField(window, "_metrics", ScreenshotOverlayWindow.CreateOverlayMetrics(new WinRect(0, 0, 400, 240), new Size(400, 240), 1, 1));
    SetField(window, "_selectedRegion", new WinRect(100, 80, 160, 120));
    Invoke(window, "EnterEditMode", new Rect(100, 80, 160, 120));
    return window;
  }

  private static void AdjustSelection(ScreenshotOverlayWindow window, ScreenshotOverlayWindow.SelectionAdjustmentKind kind, Point start, Point end)
  {
    Invoke(window, "BeginSelectionAdjustment", kind, start);
    Invoke(window, "UpdateSelectionAdjustment", end);
    Invoke(window, "EndSelectionAdjustment", end);
  }

  private static byte[] GetOutputPixels(ScreenshotOverlayWindow window)
  {
    var image = Assert.IsAssignableFrom<BitmapSource>(Invoke(window, "GetCurrentOutputImage"));
    var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
    image.CopyPixels(pixels, image.PixelWidth * 4, 0);
    return pixels;
  }

  private static ScreenshotAnnotationSession GetSession(Window window) => GetField<ScreenshotAnnotationSession>(window, "_annotationSession");

  private static T GetField<T>(Window window, string name) => (T)window.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

  private static void SetField(Window window, string name, object value) => window.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);

  private static object? Invoke(Window window, string name, params object[] arguments) => window.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, arguments);
}
