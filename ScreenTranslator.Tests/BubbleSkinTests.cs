using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class BubbleSkinTests
{
  [Fact]
  public void PortableSkin_RoundTripsEmbeddedImageAndCustomFont()
  {
    WpfTestThread.Run(() =>
    {
      var skin = new BubbleSkin
      {
        Name = "自制皮肤",
        Appearance = new()
        {
          BackgroundColor = "#304050",
          TextColor = "#FEFEFE",
          FontFamily = "Cascadia Mono",
          Padding = 19,
          BackgroundImageBase64 = CreatePng(),
          BackgroundImageOpacity = 0.35,
        },
      };

      var restored = BubbleSkinService.Deserialize(BubbleSkinService.Serialize(skin));
      Assert.Equal(skin.Name, restored.Name);
      Assert.True(BubbleSkinService.Matches(skin.Appearance, restored.Appearance));
      Assert.IsType<DrawingBrush>(BubbleSkinService.CreateBackground(restored.Appearance));
      restored.Appearance.Padding = 20;
      Assert.Equal(19, skin.Appearance.Padding);
    });
  }

  [Theory]
  [InlineData("null")]
  [InlineData("{}")]
  [InlineData("{\"Name\":\"skin\"}")]
  [InlineData("{\"Name\":\"skin\",\"Appearance\":null}")]
  [InlineData("{\"Version\":2,\"Name\":\"skin\",\"Appearance\":{}}")]
  [InlineData("{\"Name\":\" \",\"Appearance\":{}}")]
  public void Import_RejectsMissingAppearanceOrUnsupportedFormat(string json)
  {
    Assert.Throws<InvalidDataException>(() => BubbleSkinService.Deserialize(json));
  }

  [Theory]
  [InlineData("\"BackgroundColor\":\"invalid\"")]
  [InlineData("\"TextColor\":null")]
  [InlineData("\"FontSize\":25")]
  [InlineData("\"CornerRadius\":-1")]
  [InlineData("\"Padding\":100")]
  [InlineData("\"MaxWidthRatio\":1.5")]
  [InlineData("\"BackgroundImageOpacity\":-0.1")]
  [InlineData("\"FontFamily\":\"https://example.com/font/#Remote\"")]
  [InlineData("\"BackgroundImageBase64\":\"not-an-image\"")]
  public void Import_RejectsInvalidAppearanceBeforeApplyingIt(string property)
  {
    var json = "{\"Name\":\"skin\",\"Appearance\":{" + property + "}}";
    Assert.Throws<InvalidDataException>(() => BubbleSkinService.Deserialize(json));
  }

  [Fact]
  public void Import_RejectsOversizedImageDimensions()
  {
    WpfTestThread.Run(() =>
    {
      var appearance = new BubbleSettings { BackgroundImageBase64 = CreatePng(4097) };
      Assert.Throws<InvalidDataException>(() => BubbleSkinService.ValidateAppearance(appearance));
    });
  }

  [Fact]
  public async Task ImportFile_AcceptsUtf8BomAndCaseInsensitiveProperties()
  {
    var json = "{\"name\":\" 手写皮肤 \",\"appearance\":{\"backgroundColor\":\"#123456\"}}";
    var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray();
    var path = await WriteInputAsync(bytes);

    var skin = await BubbleSkinService.ImportAsync(path);

    Assert.Equal("手写皮肤", skin.Name);
    Assert.Equal("#123456", skin.Appearance.BackgroundColor);
  }

  [Fact]
  public async Task ImportFile_RejectsOversizedFileBeforeParsing()
  {
    var path = NewInputPath();
    using (var stream = new FileStream(path, FileMode.CreateNew))
      stream.SetLength(BubbleSkinService.MaxSkinBytes + 1);

    await Assert.ThrowsAsync<InvalidDataException>(() => BubbleSkinService.ImportAsync(path));
  }

  [Fact]
  public async Task ImportImage_RejectsNonImageAndHonorsCancellation()
  {
    var path = await WriteInputAsync(Encoding.UTF8.GetBytes("plain text"));
    await Assert.ThrowsAsync<InvalidDataException>(() => BubbleSkinService.ImportImageAsync(path));
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BubbleSkinService.ImportImageAsync(path, cancellation.Token));
  }

  [Fact]
  public void Background_BlendsImageOverColorAndFallsBackForDamagedSavedImage()
  {
    WpfTestThread.Run(() =>
    {
      var appearance = new BubbleSettings
      {
        BackgroundColor = "#0000FF",
        BackgroundImageBase64 = CreatePng(),
        BackgroundImageOpacity = 0.5,
      };
      var visual = new DrawingVisual();
      using (var context = visual.RenderOpen())
        context.DrawRectangle(BubbleSkinService.CreateBackground(appearance), null, new Rect(0, 0, 1, 1));
      var bitmap = new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32);
      bitmap.Render(visual);
      var pixel = new byte[4];
      bitmap.CopyPixels(pixel, 4, 0);
      Assert.InRange(pixel[0], 126, 129);
      Assert.InRange(pixel[2], 126, 129);
      Assert.Equal(255, pixel[3]);

      appearance.BackgroundImageBase64 = "damaged";
      var fallback = Assert.IsType<SolidColorBrush>(BubbleSkinService.CreateBackground(appearance));
      Assert.Equal(Colors.Blue, fallback.Color);
    });
  }

  [Fact]
  public void OldSettings_KeepTheirAppearanceAndReceiveNewDefaults()
  {
    var settings = JsonSerializer.Deserialize<AppSettings>("{\"Bubble\":{\"BackgroundColor\":\"#AABBCC\",\"FontSize\":18}}");

    Assert.NotNull(settings);
    Assert.Equal("#AABBCC", settings.Bubble.BackgroundColor);
    Assert.Equal(18, settings.Bubble.FontSize);
    Assert.Null(settings.Bubble.BackgroundImageBase64);
    Assert.Equal(1, settings.Bubble.BackgroundImageOpacity);
    Assert.Empty(settings.CustomBubbleSkins);
  }

  [Fact]
  public void SettingsPicker_SharesLibraryAndKeepsBubbleEditsIndependentUntilSave()
  {
    RunSettingsTest((window, settings) =>
    {
      var originalColor = settings.Settings.Bubble.BackgroundColor;
      window.SkinCombo.SelectedIndex = 2; // Midnight
      window.SkinNameText.Text = "My midnight";
      window.SaveSkinButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      window.SaveSkinButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

      Assert.Equal(6, window.SkinCombo.Items.Count);
      Assert.Equal(window.SkinCombo.Items.Count, window.PH_SkinCombo.Items.Count);
      Assert.Contains("(2)", window.SkinNameText.Text);
      window.PH_SkinCombo.SelectedIndex = 4;
      Assert.Equal(window.BgColorText.Text, window.PH_BgColorText.Text);

      window.ResetBubbleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      Assert.Equal(originalColor, window.BgColorText.Text);
      Assert.NotEqual(window.BgColorText.Text, window.PH_BgColorText.Text);
      Assert.Equal(originalColor, settings.Settings.Bubble.BackgroundColor);
      Assert.Empty(settings.Settings.CustomBubbleSkins);
    });
  }

  [Fact]
  public void SettingsPicker_ReloadsPortableSkinAndResetDoesNotRemoveIt()
  {
    RunSettingsTest((window, settings) =>
    {
      window.SkinCombo.SelectedIndex = 4;
      Assert.IsType<DrawingBrush>(window.BubblePreview.Background);
      Assert.Equal("Cascadia Mono", window.FontFamilyCombo.SelectedItem);
      window.ClearSkinImageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      Assert.IsType<SolidColorBrush>(window.BubblePreview.Background);
      Assert.False(window.ImageOpacitySlider.IsEnabled);
      window.SkinCombo.SelectedIndex = 4;
      Assert.IsType<DrawingBrush>(window.BubblePreview.Background);
      window.ResetBubbleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
      Assert.IsType<SolidColorBrush>(window.BubblePreview.Background);
      Assert.Equal(5, window.SkinCombo.Items.Count);
      Assert.Single(settings.Settings.CustomBubbleSkins);
    }, settings => settings.CustomBubbleSkins.Add(new BubbleSkin
    {
      Name = "Portable",
      Appearance = new() { FontFamily = "Cascadia Mono", BackgroundImageBase64 = CreatePng() },
    }));
  }

  private static string CreatePng(int width = 1)
  {
    var pixels = new byte[width * 4];
    for (var i = 0; i < width; i++)
    {
      pixels[i * 4 + 2] = 255;
      pixels[i * 4 + 3] = 255;
    }
    var bitmap = BitmapSource.Create(width, 1, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var stream = new MemoryStream();
    encoder.Save(stream);
    return Convert.ToBase64String(stream.ToArray());
  }

  private static string NewInputPath() => Path.Combine(AppContext.BaseDirectory, $"skin-input-{Guid.NewGuid():N}.json");

  private static async Task<string> WriteInputAsync(byte[] bytes)
  {
    var path = NewInputPath();
    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
    await stream.WriteAsync(bytes);
    return path;
  }

  private static void RunSettingsTest(Action<SettingsWindow, SettingsService> test, Action<AppSettings>? configure = null)
  {
    WpfTestThread.Run(() =>
    {
      var resources = new ResourceDictionary
      {
        ["WindowBackgroundBrush"] = Brushes.WhiteSmoke,
        ["SurfaceBrush"] = Brushes.White,
        ["PrimaryTextBrush"] = Brushes.Black,
        ["SecondaryTextBrush"] = Brushes.DimGray,
        ["HoverBrush"] = Brushes.LightGray,
        ["AccentBrush"] = Brushes.DodgerBlue,
        [typeof(Button)] = new Style(typeof(Button)),
      };
      resources.MergedDictionaries.Add(new ResourceDictionary
      {
        Source = new Uri("pack://application:,,,/transtools;component/Resources/Strings.en.xaml"),
      });
      Application.Current.Resources.MergedDictionaries.Add(resources);
      try
      {
        var settings = new SettingsService();
        configure?.Invoke(settings.Settings);
        var window = new SettingsWindow(settings);
        try { test(window, settings); }
        finally { window.Close(); }
      }
      finally { Application.Current.Resources.MergedDictionaries.Remove(resources); }
    });
  }
}
