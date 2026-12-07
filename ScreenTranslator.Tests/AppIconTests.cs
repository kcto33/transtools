using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class AppIconTests
{
  [Fact]
  public void TrayIconAsset_ContainsStandardSquareMultiResolutionFrames()
  {
    var icoPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ScreenTranslator", "Assets", "tray.ico");
    Assert.True(File.Exists(icoPath), $"Missing icon asset at {icoPath}");

    using var stream = File.OpenRead(icoPath);
    var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

    Assert.True(decoder.Frames.Count >= 5);
    Assert.All(decoder.Frames, frame => Assert.Equal(frame.PixelWidth, frame.PixelHeight));

    var sizes = decoder.Frames.Select(f => f.PixelWidth).ToHashSet();
    Assert.Contains(16, sizes);
    Assert.Contains(32, sizes);
    Assert.Contains(48, sizes);
    Assert.Contains(256, sizes);
  }

  [Fact]
  public void ProjectFile_ConfiguresApplicationIcon()
  {
    var csprojPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ScreenTranslator", "ScreenTranslator.csproj");
    var content = File.ReadAllText(csprojPath);

    Assert.Contains("<ApplicationIcon>Assets\\tray.ico</ApplicationIcon>", content);
  }

  [Fact]
  public void AppIconService_AndSettingsWindow_LoadSquareIcon()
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
        [typeof(System.Windows.Controls.Button)] = new Style(typeof(System.Windows.Controls.Button)),
      };
      resources.MergedDictionaries.Add(new ResourceDictionary
      {
        Source = new Uri("pack://application:,,,/transtools;component/Resources/Strings.zh-CN.xaml"),
      });
      Application.Current.Resources.MergedDictionaries.Add(resources);
      try
      {
        var windowIcon = Assert.IsAssignableFrom<BitmapSource>(AppIconService.TryGetWindowIcon());
        Assert.Equal(windowIcon.PixelWidth, windowIcon.PixelHeight);
        Assert.True(windowIcon.PixelWidth >= 32);

        var brandIcon = Assert.IsAssignableFrom<BitmapSource>(AppIconService.TryGetBrandImage());
        Assert.Equal(brandIcon.PixelWidth, brandIcon.PixelHeight);
        Assert.True(brandIcon.PixelWidth >= 64);

        var window = new SettingsWindow(new SettingsService());
        try
        {
          Assert.NotNull(window.Icon);
          Assert.NotNull(window.BrandIcon);
        }
        finally
        {
          window.Close();
        }
      }
      finally
      {
        Application.Current.Resources.MergedDictionaries.Remove(resources);
      }
    });
  }
}
