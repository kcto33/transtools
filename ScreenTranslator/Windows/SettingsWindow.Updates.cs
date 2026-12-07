using System.Windows;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using WpfBrushes = System.Windows.Media.Brushes;

namespace ScreenTranslator.Windows;

public partial class SettingsWindow
{
  private AppUpdateService? _updates;
  private CancellationTokenSource? _updateDownloadCts;
  private bool _updatesClosed;
  private string? _updateUiErrorKey;

  private void InitializeUpdateControls()
  {
    AutoUpdateCheck.IsChecked = _settings.Settings.CheckForUpdatesAutomatically;
    RefreshUpdateControls();
    Closed += (_, _) =>
    {
      _updatesClosed = true;
      // Downloads can be cancelled on close; an installer already launched completes its handoff.
      if (_updates?.Status.Phase != AppUpdatePhase.Installing)
        _updateDownloadCts?.Cancel();
      if (_updates is not null)
        _updates.StatusChanged -= OnUpdateStatusChanged;
    };
  }

  internal void AttachUpdates(AppUpdateService updates)
  {
    if (_updates is not null)
      _updates.StatusChanged -= OnUpdateStatusChanged;
    _updates = updates;
    _updates.StatusChanged += OnUpdateStatusChanged;
    RefreshUpdateControls();
  }

  internal void ShowUpdates()
  {
    SettingsTabs.SelectedIndex = 0;
    UpdateCard.BringIntoView();
  }

  private void OnUpdateStatusChanged(object? sender, EventArgs e)
  {
    if (!_updatesClosed && !Dispatcher.HasShutdownStarted)
      _ = Dispatcher.InvokeAsync(RefreshUpdateControls);
  }

  private void RefreshUpdateControls()
  {
    if (_updatesClosed)
      return;
    var status = _updates?.Status ?? new AppUpdateStatus(AppUpdatePhase.Idle);
    var version = status.Release?.Version.ToString() ?? "";
    var key = _updateUiErrorKey ?? status.ErrorKey ?? status.Phase switch
    {
      AppUpdatePhase.Checking => "Update_Checking",
      AppUpdatePhase.UpToDate => "Update_UpToDate",
      AppUpdatePhase.Available => "Update_Available",
      AppUpdatePhase.Downloading => "Update_Downloading",
      AppUpdatePhase.Ready => "Update_Ready",
      AppUpdatePhase.Installing => "Update_Installing",
      _ => "Update_Idle",
    };
    UpdateStatusText.Text = string.Format(LocalizationService.S(key), version, status.Progress);
    UpdateStatusText.Foreground = status.ErrorKey is null && _updateUiErrorKey is null
      ? (System.Windows.Media.Brush)FindResource("SecondaryTextBrush")
      : WpfBrushes.Firebrick;
    CheckUpdatesButton.IsEnabled = _updates is not null && !status.IsBusy && status.Phase != AppUpdatePhase.Ready;
    UpdateActionButton.IsEnabled = _updates is not null && !status.IsBusy && status.Release is not null;
    UpdateActionButton.Opacity = UpdateActionButton.IsEnabled ? 1 : 0.45;
    UpdateActionButton.Content = LocalizationService.S(status.Phase == AppUpdatePhase.Ready
      ? "Update_RestartInstall" : "Update_DownloadInstall");
    UpdateProgressBar.Visibility = status.Phase == AppUpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;
    UpdateProgressBar.Value = status.Progress;
    CancelUpdateButton.Visibility = status.Phase == AppUpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;
    UpdateNotesText.Text = status.Release?.Notes ?? "";
    UpdateNotesExpander.Visibility = string.IsNullOrWhiteSpace(UpdateNotesText.Text) ? Visibility.Collapsed : Visibility.Visible;
  }

  private void OnAutomaticUpdatesClick(object sender, RoutedEventArgs e)
  {
    _settings.Settings.CheckForUpdatesAutomatically = AutoUpdateCheck.IsChecked == true;
    _settings.Save();
  }

  private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
  {
    if (_updates is null)
      return;
    try
    {
      _updateUiErrorKey = null;
      await _updates.CheckAsync();
    }
    catch (OperationCanceledException)
    {
      // The application is exiting.
    }
  }

  private async void OnUpdateActionClick(object sender, RoutedEventArgs e)
  {
    if (_updates is null || _updateDownloadCts is not null)
      return;

    using var download = new CancellationTokenSource();
    _updateDownloadCts = download;
    try
    {
      _updateUiErrorKey = null;
      if (!await _updates.DownloadAsync(download.Token) || _updatesClosed)
        return;
      if (!Save(forUpdate: true))
        return;
      try
      {
        await _settings.SaveForUpdateAsync(download.Token);
      }
      catch (OperationCanceledException)
      {
        throw;
      }
      catch (Exception)
      {
        _updateUiErrorKey = "Update_SettingsSaveFailed";
        return;
      }
      if (await _updates.StartInstallerAsync(_settings.SettingsPath, download.Token))
        System.Windows.Application.Current.Shutdown();
    }
    catch (OperationCanceledException)
    {
      // Cancel leaves the original installation and configuration intact.
    }
    catch (Exception)
    {
      _updateUiErrorKey = "Update_InstallFailed";
    }
    finally
    {
      _updateDownloadCts = null;
      RefreshUpdateControls();
    }
  }

  private void OnCancelUpdateClick(object sender, RoutedEventArgs e) => _updateDownloadCts?.Cancel();
}
