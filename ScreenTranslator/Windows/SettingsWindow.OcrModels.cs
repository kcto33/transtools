using System.Windows;
using ScreenTranslator.Services;

namespace ScreenTranslator.Windows;

public partial class SettingsWindow
{
  private CancellationTokenSource? _ocrModelDownloadCts;

  private void InitializeOcrModelControls()
  {
    DownloadOcrModelButton.Click += async (_, _) => await DownloadOcrModelAsync();
    DeleteOcrModelButton.Click += (_, _) => DeleteOcrModel();
    Closed += (_, _) =>
    {
      _ocrModelDownloadCts?.Cancel();
      _ocrModelDownloadCts?.Dispose();
      _ocrModelDownloadCts = null;
    };

    RefreshOcrModelStatus();
  }

  private void RefreshOcrModelStatus()
  {
    var manager = RapidOcrModelManager.Default;
    var isReady = manager.IsReady;
    DeleteOcrModelButton.IsEnabled = true;

    if (isReady)
    {
      var sizeMb = manager.GetInstalledSizeBytes() / (1024.0 * 1024.0);
      OcrModelStatusText.Text = string.Format(
        LocalizationService.GetString("Settings_LocalOcr_StatusInstalled", "Ready ({0:F1} MB · PP-OCRv5 active)"),
        sizeMb);
      DownloadOcrModelButton.Visibility = Visibility.Collapsed;
      DeleteOcrModelButton.Visibility = Visibility.Visible;
    }
    else
    {
      OcrModelStatusText.Text = LocalizationService.GetString(
        "Settings_LocalOcr_StatusNotInstalled",
        "Not downloaded (currently using Windows OCR)");
      DownloadOcrModelButton.Visibility = Visibility.Visible;
      DownloadOcrModelButton.IsEnabled = true;
      DeleteOcrModelButton.Visibility = Visibility.Collapsed;
    }

    OcrModelProgressBar.Visibility = Visibility.Collapsed;
  }

  private async Task DownloadOcrModelAsync()
  {
    _ocrModelDownloadCts?.Cancel();
    _ocrModelDownloadCts?.Dispose();
    var cts = new CancellationTokenSource();
    _ocrModelDownloadCts = cts;

    DownloadOcrModelButton.IsEnabled = false;
    DeleteOcrModelButton.IsEnabled = false;
    OcrModelProgressBar.Value = 0;
    OcrModelProgressBar.Visibility = Visibility.Visible;

    var progress = new Progress<RapidOcrDownloadProgress>(p =>
    {
      if (cts.IsCancellationRequested)
        return;

      var percent = (int)Math.Round(Math.Clamp(p.ProgressFraction, 0, 1) * 100);
      OcrModelProgressBar.Value = percent;
      OcrModelStatusText.Text = string.Format(
        LocalizationService.GetString("Settings_LocalOcr_StatusDownloading", "Downloading {0} ({1}%)…"),
        p.CurrentFileName,
        percent);
    });

    try
    {
      await RapidOcrModelManager.Default.EnsureDownloadedAsync(progress, cts.Token);
      RapidOcrEngineService.Shared.ResetEngine();
      RefreshOcrModelStatus();
    }
    catch (OperationCanceledException)
    {
      RefreshOcrModelStatus();
    }
    catch (Exception ex)
    {
      OcrModelProgressBar.Visibility = Visibility.Collapsed;
      DownloadOcrModelButton.IsEnabled = true;
      DeleteOcrModelButton.IsEnabled = true;
      OcrModelStatusText.Text = string.Format(
        LocalizationService.GetString("Settings_LocalOcr_StatusFailed", "Download failed: {0}"),
        ex.Message);
    }
  }

  private void DeleteOcrModel()
  {
    RapidOcrEngineService.Shared.ResetEngine();
    RapidOcrModelManager.Default.DeleteModels();
    RefreshOcrModelStatus();
  }
}
