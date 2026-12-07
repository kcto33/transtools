using System.Windows;
using ScreenTranslator.Services;

namespace ScreenTranslator.Windows;

public partial class SettingsWindow
{
  private void OpenSharedAccess_Click(object sender, RoutedEventArgs e)
  {
    new SharedAccessWindow(_settings) { Owner = this }.ShowDialog();
    UpdateSharedAccessSummary();
  }

  private void SharedAccessSummary_Loaded(object sender, RoutedEventArgs e) => UpdateSharedAccessSummary();

  private void UpdateSharedAccessSummary() => SharedAccessSummary.Text = LocalizationService.S(
    _settings.SharedAccess.IsEnabled ? "Access_Enabled" : "Access_Disabled");
}
