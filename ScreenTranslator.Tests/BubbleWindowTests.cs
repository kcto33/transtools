using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ScreenTranslator.Models;
using ScreenTranslator.Windows;
using Xunit;
using Screen = System.Windows.Forms.Screen;
using WpfButton = System.Windows.Controls.Button;

namespace ScreenTranslator.Tests;

public sealed class BubbleWindowTests
{
  [Theory]
  [InlineData("zh-Hans", "en", "EN")]
  [InlineData("zh-Hant", "en", "EN")]
  [InlineData("en", "zh-Hans", "中")]
  [InlineData("ja", "zh-Hans", "中")]
  [InlineData(null, "zh-Hans", "中")]
  public void AlternateTargetLanguage_TogglesBetweenChineseAndEnglish(string? current, string expectedTarget, string expectedBadge)
  {
    var alt = BubbleWindow.GetAlternateTargetLanguage(current);
    Assert.Equal(expectedTarget, alt);
    Assert.Equal(expectedBadge, BubbleWindow.GetShortLanguageBadge(alt));
  }

  [Fact]
  public void BubbleWindow_LoadingPinAndRetranslate_UpdateDynamicStripAndContent()
  {
    WpfTestThread.Run(() =>
    {
      var resources = new ResourceDictionary();
      resources.MergedDictionaries.Add(new ResourceDictionary
      {
        Source = new Uri("pack://application:,,,/transtools;component/Resources/Strings.zh-CN.xaml"),
      });
      System.Windows.Application.Current.Resources.MergedDictionaries.Add(resources);
      try
      {
        var requestedTargets = new List<string>();
        var screen = Screen.PrimaryScreen!;
        var bubble = new BubbleWindow(
          screen,
          new BubbleSettings(),
          (text, targetLang, _) =>
          {
            requestedTargets.Add(targetLang);
            return Task.FromResult(targetLang == "en" ? "Supports carousel switching" : "支持轮播切换");
          });
        try
        {
          var anchor = new Rectangle(screen.WorkingArea.Left + 200, screen.WorkingArea.Top + 200, 80, 24);
          bubble.ShowPlaceholder(anchor);
          Assert.Equal(Visibility.Visible, ((FrameworkElement)bubble.FindName("StripLoadingContent")).Visibility);

          bubble.SetTranslation(anchor, "支持轮播切换", "Supports carousel switching", sourceLanguage: "en", targetLanguage: "zh-Hans");
          Assert.Equal(Visibility.Collapsed, ((FrameworkElement)bubble.FindName("StripLoadingContent")).Visibility);
          Assert.Equal(Visibility.Visible, ((FrameworkElement)bubble.FindName("SpeakButton")).Visibility);
          Assert.Equal("EN", ((TextBlock)bubble.FindName("RetranslateLangText")).Text);

          // Pin toggle
          var pinBtn = (WpfButton)bubble.FindName("PinButton");
          pinBtn.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
          Assert.Equal(Visibility.Visible, ((FrameworkElement)bubble.FindName("PinnedDot")).Visibility);
          Assert.Equal(Visibility.Visible, ((FrameworkElement)bubble.FindName("ClosePinnedButton")).Visibility);

          // Retranslate to English
          var retranslateBtn = (WpfButton)bubble.FindName("RetranslateButton");
          retranslateBtn.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
          Drain(bubble.Dispatcher);

          Assert.Equal(["en"], requestedTargets);
          Assert.Equal("Supports carousel switching", ((TextBlock)bubble.FindName("TranslationText")).Text);
          Assert.Equal("中", ((TextBlock)bubble.FindName("RetranslateLangText")).Text);

          // Copy button uses async Win32 clipboard off UI thread and shows CopyStatusBadge
          var copyBtn = (WpfButton)bubble.FindName("CopyButton");
          copyBtn.RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
          PumpUntil(() => ((FrameworkElement)bubble.FindName("CopyStatusBadge")).Visibility == Visibility.Visible);
          Assert.Equal(Visibility.Visible, ((FrameworkElement)bubble.FindName("CopyStatusBadge")).Visibility);
        }
        finally
        {
          bubble.Close();
        }
      }
      finally
      {
        System.Windows.Application.Current.Resources.MergedDictionaries.Remove(resources);
      }
    });
  }

  [Fact]
  public void BubbleWindow_ExpandsCleanlyFromPlaceholderToMultiLineTranslation()
  {
    WpfTestThread.Run(() =>
    {
      var screen = Screen.PrimaryScreen!;
      var bubble = new BubbleWindow(screen, new BubbleSettings());
      try
      {
        var anchor = new Rectangle(screen.WorkingArea.Left + 240, screen.WorkingArea.Top + 240, 180, 120);
        bubble.ShowPlaceholder(anchor, "Extracting text...");
        Drain(bubble.Dispatcher);

        var placeholderWidth = bubble.ActualWidth;
        var placeholderHeight = bubble.ActualHeight;
        Assert.Equal(SizeToContent.WidthAndHeight, bubble.SizeToContent);

        bubble.SetLoadingStatus("Translating…");
        Drain(bubble.Dispatcher);
        Assert.Equal("Translating…", ((TextBlock)bubble.FindName("LoadingStatusText")).Text);

        var longTranslation = string.Join(
          Environment.NewLine,
          [
            "在每次迭代中，布伦特方法使用插值曲线来逼近函数。",
            "在第一次迭代中，它是两个端点的线性插值。",
            "在随后的迭代中，该算法使用最后三个点的反二次拟合以获得更高的精度。",
            "插值曲线与 x 轴的截距被作为根的猜测值。",
          ]);
        bubble.SetTranslation(anchor, longTranslation, "Original English paragraph", sourceLanguage: "en", targetLanguage: "zh-Hans");
        Drain(bubble.Dispatcher);

        Assert.Equal(SizeToContent.WidthAndHeight, bubble.SizeToContent);
        Assert.Equal(longTranslation, ((TextBlock)bubble.FindName("TranslationText")).Text);
        Assert.True(bubble.ActualWidth > placeholderWidth + 60, $"Expected bubble width to expand beyond placeholder ({placeholderWidth:F1}), actual: {bubble.ActualWidth:F1}");
        Assert.True(bubble.ActualHeight > placeholderHeight + 20, $"Expected bubble height to expand beyond placeholder ({placeholderHeight:F1}), actual: {bubble.ActualHeight:F1}");
      }
      finally
      {
        bubble.Close();
      }
    });
  }

  [Fact]
  public async Task ClipboardThread_TrySetAndGetUnicodeText_RoundTripsQuickly()
  {
    var sample = "灵动岛复制测试 · Dynamic Island " + Guid.NewGuid().ToString("N");
    var ok = await ScreenTranslator.Services.ClipboardThread.TrySetTextAsync(sample);
    Assert.True(ok);
    var readBack = await ScreenTranslator.Services.ClipboardThread.TryGetTextAsync();
    Assert.Equal(sample, readBack);
  }

  private static void PumpUntil(Func<bool> ready)
  {
    var deadline = DateTime.UtcNow.AddSeconds(2);
    while (!ready())
    {
      if (DateTime.UtcNow > deadline)
        throw new TimeoutException("Timed out waiting for expected UI state.");
      var frame = new DispatcherFrame();
      var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
      timer.Tick += (_, _) => frame.Continue = false;
      timer.Start();
      Dispatcher.PushFrame(frame);
      timer.Stop();
    }
  }

  private static void Drain(Dispatcher dispatcher)
  {
    var frame = new DispatcherFrame();
    dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
    Dispatcher.PushFrame(frame);
  }
}
