using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfExpander = System.Windows.Controls.Expander;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfBrushes = System.Windows.Media.Brushes;

namespace ScreenTranslator.Tests;

[CollectionDefinition("Application update UI", DisableParallelization = true)]
public sealed class AppUpdateWindowCollection;

[Collection("Application update UI")]
public sealed class AppUpdateWindowTests
{
  private static readonly byte[] Package = [77, 90, 1, 2, 3, 4];

  [Fact]
  public async Task AvailableUpdate_ShowsVersionNotesAndAnEnabledInstallAction()
  {
    var root = AppUpdateServiceTests.CreateTestDirectory();
    using var http = CreateHttp();
    using var updates = new AppUpdateService(http, new Version(1, 0, 11), root);
    await updates.CheckAsync();
    WithWindow(root, updates, (window, _) =>
    {
      window.Show();
      window.ShowUpdates();
      window.UpdateLayout();
      Assert.Contains("1.0.12", Control<WpfTextBlock>(window, "UpdateStatusText").Text);
      Assert.Equal("A newer release with fixes.", Control<WpfTextBlock>(window, "UpdateNotesText").Text);
      Assert.True(Control<WpfExpander>(window, "UpdateNotesExpander").IsExpanded);
      Assert.True(Control<WpfButton>(window, "UpdateActionButton").IsEnabled);

      var preview = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
      preview.Render(window);
      var encoder = new PngBitmapEncoder();
      encoder.Frames.Add(BitmapFrame.Create(preview));
      using var output = new FileStream(Path.Combine(root, "update-settings-preview.png"), FileMode.CreateNew);
      encoder.Save(output);
    });
  }

  [Fact]
  public void ManualCheckAndAutomaticPreference_AreWiredToTheServiceAndSettings()
  {
    var root = AppUpdateServiceTests.CreateTestDirectory();
    using var http = CreateHttp();
    using var updates = new AppUpdateService(http, new Version(1, 0, 11), root);
    WithWindow(root, updates, (window, settings) =>
    {
      Assert.False(Control<WpfButton>(window, "UpdateActionButton").IsEnabled);
      Control<WpfButton>(window, "CheckUpdatesButton").RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
      PumpUntil(() => Control<WpfButton>(window, "UpdateActionButton").IsEnabled);
      Assert.Equal(AppUpdatePhase.Available, updates.Status.Phase);

      var checkbox = Control<WpfCheckBox>(window, "AutoUpdateCheck");
      checkbox.IsChecked = false;
      checkbox.RaiseEvent(new RoutedEventArgs(WpfCheckBox.ClickEvent));
      var reloaded = new SettingsService(settings.SettingsPath);
      reloaded.Load();
      Assert.False(reloaded.Settings.CheckForUpdatesAutomatically);
    });
  }

  [Fact]
  public async Task SettingsSaveFailure_PreventsTheOneClickFlowFromStartingAnInstaller()
  {
    var root = AppUpdateServiceTests.CreateTestDirectory();
    using var http = CreateHttp();
    var started = false;
    using var updates = new AppUpdateService(http, new Version(1, 0, 11), root, _ => started = true);
    await updates.CheckAsync();
    Assert.True(await updates.DownloadAsync());
    WithWindow(root, updates, (window, settings) =>
    {
      settings.Save();
      var original = File.ReadAllBytes(settings.SettingsPath);
      using var locked = new FileStream(settings.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
      Control<WpfButton>(window, "UpdateActionButton").RaiseEvent(new RoutedEventArgs(WpfButton.ClickEvent));
      PumpUntil(() => Control<WpfTextBlock>(window, "UpdateStatusText").Text == LocalizationService.S("Update_SettingsSaveFailed"));
      Assert.False(started);
      Assert.Equal(original, File.ReadAllBytes(settings.SettingsPath));
      Assert.Equal(AppUpdatePhase.Ready, updates.Status.Phase);
    });
  }

  [Fact]
  public async Task UpToDate_ShowsFormattedMarkdownReleaseNotesWithoutRawSyntax()
  {
    var root = AppUpdateServiceTests.CreateTestDirectory();
    const string markdownNotes = "### Highlights\n- **Toolbar**: cleaner icons with `Ctrl+Z` support.";
    using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
      Content = new StringContent(JsonSerializer.Serialize(new
      {
        tag_name = "v1.0.14",
        draft = false,
        prerelease = false,
        body = markdownNotes,
        assets = Array.Empty<object>(),
      })),
    }));
    using var updates = new AppUpdateService(http, new Version(1, 0, 14), root);
    await updates.CheckAsync();

    WithWindow(root, updates, (window, _) =>
    {
      var expander = Control<WpfExpander>(window, "UpdateNotesExpander");
      var notesBlock = Control<WpfTextBlock>(window, "UpdateNotesText");

      Assert.Equal(Visibility.Visible, expander.Visibility);
      Assert.True(expander.IsExpanded);
      Assert.Contains("1.0.14", expander.Header?.ToString());
      Assert.False(Control<WpfButton>(window, "UpdateActionButton").IsEnabled);

      var renderedText = notesBlock.Text;
      Assert.Contains("Highlights", renderedText);
      Assert.Contains("• Toolbar: cleaner icons with", renderedText);
      Assert.Contains("Ctrl+Z", renderedText);
      Assert.DoesNotContain("###", renderedText);
      Assert.DoesNotContain("**", renderedText);
      Assert.DoesNotContain("`", renderedText);
      Assert.NotEmpty(Control<WpfTextBlock>(window, "UpdateNotesRichText").Inlines);
    });
  }

  private static HttpClient CreateHttp() => new(new StubHandler(request =>
  {
    if (request.RequestUri!.Host != "api.github.com")
      return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) };
    return new HttpResponseMessage(HttpStatusCode.OK)
    {
      Content = new StringContent(JsonSerializer.Serialize(new
      {
        tag_name = "v1.0.12", draft = false, prerelease = false, body = "A newer release with fixes.",
        assets = new[] { new
        {
          name = "transtools-1.0.12-setup.exe", state = "uploaded", size = Package.Length,
          digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Package)),
          browser_download_url = "https://github.com/kcto33/transtools/releases/download/v1.0.12/transtools-1.0.12-setup.exe",
        } },
      })),
    };
  }));

  private static void WithWindow(string root, AppUpdateService updates, Action<SettingsWindow, SettingsService> check) =>
    WpfTestThread.Run(() =>
    {
      var resources = new ResourceDictionary
      {
        ["WindowBackgroundBrush"] = WpfBrushes.WhiteSmoke,
        ["SurfaceBrush"] = WpfBrushes.White,
        ["PrimaryTextBrush"] = WpfBrushes.Black,
        ["SecondaryTextBrush"] = WpfBrushes.DimGray,
        ["HoverBrush"] = WpfBrushes.LightGray,
        ["AccentBrush"] = WpfBrushes.DodgerBlue,
        [typeof(WpfButton)] = new Style(typeof(WpfButton)),
      };
      resources.MergedDictionaries.Add(new ResourceDictionary
      {
        Source = new Uri("pack://application:,,,/transtools;component/Resources/Strings.en.xaml"),
      });
      System.Windows.Application.Current.Resources.MergedDictionaries.Add(resources);
      try
      {
        var settings = new SettingsService(Path.Combine(root, "settings.json"));
        var window = new SettingsWindow(settings);
        window.AttachUpdates(updates);
        try { check(window, settings); }
        finally { window.Close(); }
      }
      finally { System.Windows.Application.Current.Resources.MergedDictionaries.Remove(resources); }
    });

  private static T Control<T>(SettingsWindow window, string name) where T : FrameworkElement =>
    Assert.IsType<T>(window.FindName(name));

  private static void PumpUntil(Func<bool> ready)
  {
    var deadline = DateTime.UtcNow.AddSeconds(4);
    while (!ready())
    {
      if (DateTime.UtcNow > deadline) throw new TimeoutException("The update controls did not reach the expected state.");
      var frame = new DispatcherFrame();
      var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
      timer.Tick += (_, _) => frame.Continue = false;
      timer.Start();
      Dispatcher.PushFrame(frame);
      timer.Stop();
    }
  }

  private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(send(request));
  }
}
