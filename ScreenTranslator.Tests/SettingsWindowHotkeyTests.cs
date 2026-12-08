using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ScreenTranslator.Services;
using ScreenTranslator.Windows;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class SettingsWindowHotkeyTests
{
  [Fact]
  public void SelectingHotkeysTab_DoesNotAutoEnterRecordingMode()
  {
    var suspendCount = 0;
    var resumeCount = 0;

    RunSettingsTest(
      (window, _) =>
      {
        window.SettingsTabs.SelectedIndex = 1;
        window.HotkeyText.RaiseEvent(new RoutedEventArgs(UIElement.GotFocusEvent));

        Assert.Equal("Ctrl+Alt+T", window.HotkeyText.Text);
        Assert.False(SettingsWindow.GetIsRecordingHotkey(window.HotkeyText));
        Assert.Equal(0, suspendCount);
        Assert.Equal(0, resumeCount);
      },
      suspendHotkeys: () => suspendCount++,
      resumeHotkeys: () => resumeCount++);
  }

  [Fact]
  public void ClickingHotkeyBox_EntersRecordingAndCancelsCleanlyOnTabSwitchOrClose()
  {
    var suspendCount = 0;
    var resumeCount = 0;

    RunSettingsTest(
      (window, _) =>
      {
        var expectedPlaceholder = LocalizationService.GetString("Settings_HotkeyPlaceholder", "Press key combination...");
        window.SettingsTabs.SelectedIndex = 1;

        var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
          RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
        };
        window.HotkeyText.RaiseEvent(click);

        Assert.True(SettingsWindow.GetIsRecordingHotkey(window.HotkeyText));
        Assert.Equal(expectedPlaceholder, window.HotkeyText.Text);
        Assert.Equal(1, suspendCount);
        Assert.Equal(0, resumeCount);

        // Clicking the same recording box again keeps the original value intact and avoids double-suspend.
        var secondClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
          RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
        };
        window.HotkeyText.RaiseEvent(secondClick);
        Assert.Equal(1, suspendCount);

        // Switching tabs cancels recording, restores original hotkey, and resumes global hotkeys.
        window.SettingsTabs.SelectedIndex = 0;
        Assert.False(SettingsWindow.GetIsRecordingHotkey(window.HotkeyText));
        Assert.Equal("Ctrl+Alt+T", window.HotkeyText.Text);
        Assert.Equal(1, resumeCount);

        // Starting recording again and closing the window still resumes global hotkeys cleanly.
        window.SettingsTabs.SelectedIndex = 1;
        var thirdClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
          RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
        };
        window.HotkeyText.RaiseEvent(thirdClick);
        Assert.True(SettingsWindow.GetIsRecordingHotkey(window.HotkeyText));
        Assert.Equal(2, suspendCount);
      },
      suspendHotkeys: () => suspendCount++,
      resumeHotkeys: () => resumeCount++);

    Assert.Equal(2, resumeCount);
  }

  private static void RunSettingsTest(
    Action<SettingsWindow, SettingsService> test,
    Action? suspendHotkeys = null,
    Action? resumeHotkeys = null)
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
        var window = new SettingsWindow(
          settings,
          suspendHotkeys: suspendHotkeys,
          resumeHotkeys: resumeHotkeys);
        try
        {
          test(window, settings);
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
