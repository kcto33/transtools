using System.IO;
using System.Windows;
using ScreenTranslator.Services;

namespace ScreenTranslator.Windows;

public partial class SharedAccessWindow : Window
{
  private readonly SettingsService _settings;
  private readonly CancellationTokenSource _lifetime = new();
  private bool _busy;
  private bool _closed;

  public SharedAccessWindow(SettingsService settings)
  {
    InitializeComponent();
    _settings = settings;
    EndpointInput.Text = settings.Settings.SharedAccess.Endpoint;
    UpdateState();
    Closed += (_, _) =>
    {
      _closed = true;
      _lifetime.Cancel();
      if (!_busy)
        _lifetime.Dispose();
    };
  }

  private async void Activate_Click(object sender, RoutedEventArgs e)
  {
    if (_busy)
      return;
    SetBusy(true);
    StatusText.Text = LocalizationService.S("Access_Connecting");
    try
    {
      if (string.IsNullOrWhiteSpace(InviteInput.Password) &&
          EndpointInput.Text.Trim().TrimEnd('/') == _settings.Settings.SharedAccess.Endpoint.TrimEnd('/') &&
          !string.IsNullOrWhiteSpace(_settings.Settings.SharedAccess.TokenProtected))
        await _settings.SharedAccess.ResumeAsync(_lifetime.Token);
      else
        await _settings.SharedAccess.ActivateAsync(EndpointInput.Text, InviteInput.Password, _lifetime.Token);
      InviteInput.Clear();
      UpdateState();
      try
      {
        await _settings.SharedAccess.WarmUpAsync(_lifetime.Token);
      }
      catch (SharedAccessException ex) when (ex.MessageKey == "Access_Unavailable")
      {
        StatusText.Text = LocalizationService.S("Access_EnabledPending");
      }
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
    {
      // The dialog was closed.
    }
    catch (SharedAccessException ex)
    {
      StatusText.Text = ex.Message;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
    {
      StatusText.Text = LocalizationService.S("Access_SaveFailed");
    }
    finally
    {
      SetBusy(false);
      if (_closed)
        _lifetime.Dispose();
    }
  }

  private async void Disable_Click(object sender, RoutedEventArgs e)
  {
    if (_busy)
      return;
    SetBusy(true);
    try
    {
      await _settings.SharedAccess.DisableAsync(_lifetime.Token);
      UpdateState();
    }
    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
    {
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      StatusText.Text = LocalizationService.S("Access_SaveFailed");
    }
    finally
    {
      SetBusy(false);
      if (_closed)
        _lifetime.Dispose();
    }
  }

  private void UpdateState()
  {
    var enabled = _settings.SharedAccess.IsEnabled;
    StatusText.Text = LocalizationService.S(enabled ? "Access_Enabled" : "Access_Disabled");
    DisableButton.IsEnabled = enabled && !_busy;
  }

  private void SetBusy(bool busy)
  {
    _busy = busy;
    ActivateButton.IsEnabled = !busy;
    DisableButton.IsEnabled = !busy && _settings.SharedAccess.IsEnabled;
    InviteInput.IsEnabled = EndpointInput.IsEnabled = !busy;
  }
}
