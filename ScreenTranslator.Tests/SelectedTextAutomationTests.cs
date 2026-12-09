using System.Windows;
using System.Windows.Interop;
using ScreenTranslator.Interop;
using ScreenTranslator.Services;
using Xunit;
using WpfTextBox = System.Windows.Controls.TextBox;
using Uia = Interop.UIAutomationClient;

namespace ScreenTranslator.Tests;

[CollectionDefinition("Text selection automation", DisableParallelization = true)]
public sealed class TextSelectionAutomationCollection;

[Collection("Text selection automation")]
public sealed class SelectedTextAutomationTests
{
  [Fact]
  public void PrefetchService_CanStartAndDisposeItsNativeHooksWithoutShowingAWindow()
  {
    WpfTestThread.Run(() =>
    {
      var foreground = NativeMethods.GetForegroundWindow();
      using (var service = SelectedTextPrefetchService.TryStart(() => ["Ctrl+1", "Ctrl+Q"]))
      {
        Assert.NotNull(service);
        Assert.Same(service, SelectedTextPrefetchService.Current);
        Assert.Equal(foreground, NativeMethods.GetForegroundWindow());
      }
      Assert.Null(SelectedTextPrefetchService.Current);
    });
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task NativeTextPattern_ReturnsOnlyTheSelectedRange_AndIgnoresACaret(bool selectText)
  {
    Window? window = null;
    IntPtr handle = IntPtr.Zero;
    WpfTestThread.Run(() =>
    {
      var editor = new WpfTextBox { Text = "prefix 大语言模型 suffix" };
      window = new Window
      {
        Content = editor, Width = 300, Height = 100, Left = -30000, Top = -30000,
        ShowActivated = false, ShowInTaskbar = false,
      };
      window.Show();
      window.UpdateLayout();
      editor.Select(7, selectText ? 5 : 0);
      handle = new WindowInteropHelper(window).Handle;
    });
    try
    {
      using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(4));
      var result = await Task.Run(() =>
      {
        using var scope = new AutomationComScope();
        var automation = scope.Track<Uia.IUIAutomation>(new Uia.CUIAutomation8());
        var root = scope.Track(automation.ElementFromHandle(handle));
        var condition = scope.Track(automation.CreatePropertyCondition(Uia.UIA_PropertyIds.UIA_ControlTypePropertyId,
          Uia.UIA_ControlTypeIds.UIA_EditControlTypeId));
        var editor = scope.Track(root.FindFirst(Uia.TreeScope.TreeScope_Descendants, condition));
        Assert.NotNull(editor);
        return SelectedTextAutomation.ReadSelection(editor, cancel.Token);
      }).WaitAsync(cancel.Token);
      Assert.Equal(selectText ? "大语言模型" : string.Empty, result);
    }
    finally { WpfTestThread.Run(() => window?.Close()); }
  }
}
