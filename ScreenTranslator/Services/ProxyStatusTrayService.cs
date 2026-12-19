using System.Drawing;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenTranslator.Models;
using Wpf = System.Windows.Controls;

namespace ScreenTranslator.Services;

public sealed class ProxyStatusTrayService : IDisposable
{
  internal const int UnhealthyRetryIntervalSeconds = 15;
  private static readonly TimeSpan NetworkChangeDebounce = TimeSpan.FromMilliseconds(1500);
  private static readonly TimeSpan PowerResumeDebounce = TimeSpan.FromSeconds(3);

  private readonly Dispatcher _dispatcher;
  private readonly ProxyStatusProbeService _probe;
  private readonly object _gate = new();

  private ProxyStatusSettings _settings;
  private ProxyStatusSnapshot _latestSnapshot = ProxyStatusSnapshot.CreateChecking();
  private NotifyIcon? _icon;
  private Icon? _currentTrayIcon;
  private CancellationTokenSource? _loopCts;
  private CancellationTokenSource? _probeCts;
  private CancellationTokenSource? _networkDebounceCts;
  private bool _networkSubscribed;
  private bool _powerSubscribed;
  private bool _disposed;
  private long _probeSequence;

  public event EventHandler? ShowSettingsRequested;

  public ProxyStatusTrayService(Dispatcher dispatcher, ProxyStatusSettings settings)
    : this(dispatcher, settings, new ProxyStatusProbeService())
  {
  }

  internal ProxyStatusTrayService(Dispatcher dispatcher, ProxyStatusSettings settings, ProxyStatusProbeService probe)
  {
    _dispatcher = dispatcher;
    _settings = (settings ?? new ProxyStatusSettings()).Clone();
    _probe = probe;
  }

  public void Start()
  {
    ApplySettings(_settings);
  }

  public void ApplySettings(ProxyStatusSettings settings)
  {
    if (_disposed)
      return;

    var cloned = (settings ?? new ProxyStatusSettings()).Clone();
    lock (_gate)
    {
      _settings = cloned;
    }

    StopLoopsAndListeners();

    if (!cloned.Enabled)
    {
      HideTrayIcon();
      return;
    }

    EnsureTrayIcon();
    UpdateTrayPresentation(_latestSnapshot);

    if (cloned.RefreshOnNetworkChange)
    {
      SubscribeNetworkChanges();
    }

    SubscribePowerResume();

    var loopCts = new CancellationTokenSource();
    lock (_gate)
    {
      _loopCts = loopCts;
    }

    _ = RunRefreshLoopAsync(cloned.RefreshIntervalSeconds, loopCts.Token);
  }

  public void RefreshNow()
  {
    if (_disposed)
      return;

    ProxyStatusSettings current;
    lock (_gate)
    {
      current = _settings;
    }

    if (!current.Enabled)
      return;

    _ = ProbeAndUpdateAsync(showCheckingState: true, CancellationToken.None);
  }

  internal static TimeSpan ComputeNextRefreshDelay(int configuredIntervalSeconds, ProxyStatusKind currentKind)
  {
    if (configuredIntervalSeconds <= 0)
      return Timeout.InfiniteTimeSpan;

    var seconds = currentKind is ProxyStatusKind.Error or ProxyStatusKind.Warning
      ? Math.Min(configuredIntervalSeconds, UnhealthyRetryIntervalSeconds)
      : configuredIntervalSeconds;
    return TimeSpan.FromSeconds(seconds);
  }

  private async Task RunRefreshLoopAsync(int intervalSeconds, CancellationToken ct)
  {
    await ProbeAndUpdateAsync(showCheckingState: true, ct).ConfigureAwait(false);

    if (intervalSeconds <= 0)
      return;

    try
    {
      while (!ct.IsCancellationRequested)
      {
        ProxyStatusKind currentKind;
        lock (_gate)
        {
          currentKind = _latestSnapshot.Kind;
        }

        var delay = ComputeNextRefreshDelay(intervalSeconds, currentKind);
        if (delay == Timeout.InfiniteTimeSpan)
          return;

        await Task.Delay(delay, ct).ConfigureAwait(false);
        await ProbeAndUpdateAsync(showCheckingState: false, ct).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException)
    {
      // Loop stopped or settings changed.
    }
  }

  private async Task ProbeAndUpdateAsync(bool showCheckingState, CancellationToken outerCt)
  {
    if (_disposed)
      return;

    CancellationTokenSource linkedCts;
    ProxyStatusSettings settingsSnapshot;
    long sequence;

    lock (_gate)
    {
      if (_disposed || !_settings.Enabled)
        return;

      settingsSnapshot = _settings.Clone();
      sequence = ++_probeSequence;

      var previous = _probeCts;
      linkedCts = outerCt.CanBeCanceled
        ? CancellationTokenSource.CreateLinkedTokenSource(outerCt)
        : new CancellationTokenSource();
      _probeCts = linkedCts;

      if (previous is not null)
      {
        try { previous.Cancel(); } catch { }
        previous.Dispose();
      }
    }

    if (showCheckingState)
    {
      UpdateTrayPresentation(ProxyStatusSnapshot.CreateChecking());
    }

    try
    {
      var snapshot = await _probe.ProbeAsync(settingsSnapshot, linkedCts.Token).ConfigureAwait(false);
      if (linkedCts.IsCancellationRequested || _disposed)
        return;

      lock (_gate)
      {
        if (sequence != _probeSequence || !_settings.Enabled)
          return;
        _latestSnapshot = snapshot;
      }

      UpdateTrayPresentation(snapshot);
    }
    catch (OperationCanceledException)
    {
      // Replaced by a newer probe or stopped.
    }
    catch
    {
      if (_disposed)
        return;

      var errorSnapshot = new ProxyStatusSnapshot(
        ProxyStatusKind.Error,
        ProxyStatusReason.Unreachable,
        null,
        null,
        null,
        DateTimeOffset.Now);

      lock (_gate)
      {
        if (sequence != _probeSequence || !_settings.Enabled)
          return;
        _latestSnapshot = errorSnapshot;
      }

      UpdateTrayPresentation(errorSnapshot);
    }
  }

  private void SubscribeNetworkChanges()
  {
    lock (_gate)
    {
      if (_networkSubscribed)
        return;

      NetworkChange.NetworkAddressChanged += OnNetworkChanged;
      NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
      _networkSubscribed = true;
    }
  }

  private void UnsubscribeNetworkChanges()
  {
    lock (_gate)
    {
      if (!_networkSubscribed)
        return;

      NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
      NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
      _networkSubscribed = false;
    }
  }

  private void SubscribePowerResume()
  {
    lock (_gate)
    {
      if (_powerSubscribed)
        return;

      try
      {
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _powerSubscribed = true;
      }
      catch
      {
        // Best-effort OS wake listener.
      }
    }
  }

  private void UnsubscribePowerResume()
  {
    lock (_gate)
    {
      if (!_powerSubscribed)
        return;

      try
      {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
      }
      catch
      {
        // Best-effort OS wake listener.
      }
      _powerSubscribed = false;
    }
  }

  private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
  {
    if (e.Mode != PowerModes.Resume || _disposed)
      return;

    ScheduleDebouncedRefresh(PowerResumeDebounce);
  }

  private void OnNetworkChanged(object? sender, EventArgs e)
  {
    if (_disposed)
      return;

    lock (_gate)
    {
      if (_disposed || !_settings.Enabled || !_settings.RefreshOnNetworkChange)
        return;
    }

    ScheduleDebouncedRefresh(NetworkChangeDebounce);
  }

  private void ScheduleDebouncedRefresh(TimeSpan delay)
  {
    if (_disposed)
      return;

    CancellationTokenSource debounceCts;
    lock (_gate)
    {
      if (_disposed || !_settings.Enabled)
        return;

      var previous = _networkDebounceCts;
      debounceCts = new CancellationTokenSource();
      _networkDebounceCts = debounceCts;

      if (previous is not null)
      {
        try { previous.Cancel(); } catch { }
        previous.Dispose();
      }
    }

    _ = RunDebouncedRefreshAsync(delay, debounceCts.Token);
  }

  private async Task RunDebouncedRefreshAsync(TimeSpan delay, CancellationToken ct)
  {
    try
    {
      await Task.Delay(delay, ct).ConfigureAwait(false);
      await ProbeAndUpdateAsync(showCheckingState: false, ct).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
      // Debounced by another change or cancelled.
    }
  }

  private void EnsureTrayIcon()
  {
    RunOnUiThread(() =>
    {
      if (_disposed || _icon is not null)
        return;

      _currentTrayIcon = CountryFlagIconRenderer.Render(ProxyStatusSnapshot.CreateChecking());
      _icon = new NotifyIcon
      {
        Visible = true,
        Text = ProxyStatusProbeService.FormatTooltip(ProxyStatusSnapshot.CreateChecking()),
        Icon = _currentTrayIcon,
      };
      _icon.MouseUp += OnIconMouseUp;
    });
  }

  private void HideTrayIcon()
  {
    RunOnUiThread(() =>
    {
      if (_icon is not null)
      {
        _icon.MouseUp -= OnIconMouseUp;
        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
      }

      _currentTrayIcon?.Dispose();
      _currentTrayIcon = null;
    });
  }

  private void UpdateTrayPresentation(ProxyStatusSnapshot snapshot)
  {
    RunOnUiThread(() =>
    {
      if (_disposed || _icon is null)
        return;

      Icon? nextIcon = null;
      try
      {
        nextIcon = CountryFlagIconRenderer.Render(snapshot);
        var previousIcon = _currentTrayIcon;
        _icon.Icon = nextIcon;
        _currentTrayIcon = nextIcon;
        nextIcon = null;
        previousIcon?.Dispose();

        _icon.Text = ProxyStatusProbeService.FormatTooltip(snapshot);
      }
      catch
      {
        nextIcon?.Dispose();
      }
    });
  }

  private void OnIconMouseUp(object? sender, MouseEventArgs e)
  {
    if (e.Button == MouseButtons.Left)
    {
      RefreshNow();
    }
    else if (e.Button == MouseButtons.Right)
    {
      ShowContextMenu();
    }
  }

  private void ShowContextMenu()
  {
    ProxyStatusSnapshot snapshot;
    lock (_gate)
    {
      snapshot = _latestSnapshot;
    }

    var menu = new Wpf.ContextMenu();

    var refreshItem = new Wpf.MenuItem
    {
      Header = LocalizationService.GetString("ProxyTray_RefreshNow", "Refresh now"),
    };
    refreshItem.Click += (_, _) => RefreshNow();
    menu.Items.Add(refreshItem);

    var hasIp = !string.IsNullOrWhiteSpace(snapshot.IpAddress);
    var copyIpHeader = hasIp
      ? string.Format(LocalizationService.GetString("ProxyTray_CopyIpWithValue", "Copy exit IP ({0})"), snapshot.IpAddress)
      : LocalizationService.GetString("ProxyTray_CopyIp", "Copy exit IP");
    var copyIpItem = new Wpf.MenuItem
    {
      Header = copyIpHeader,
      IsEnabled = hasIp,
    };
    copyIpItem.Click += (_, _) =>
    {
      if (!string.IsNullOrWhiteSpace(snapshot.IpAddress))
      {
        try
        {
          System.Windows.Clipboard.SetText(snapshot.IpAddress);
        }
        catch
        {
          // Best-effort clipboard copy.
        }
      }
    };
    menu.Items.Add(copyIpItem);

    menu.Items.Add(new Wpf.Separator());

    var settingsItem = new Wpf.MenuItem
    {
      Header = LocalizationService.GetString("TrayMenu_Settings", "Settings"),
    };
    settingsItem.Click += (_, _) => ShowSettingsRequested?.Invoke(this, EventArgs.Empty);
    menu.Items.Add(settingsItem);

    var window = new Window
    {
      Title = "ProxyTrayMenuProxy",
      Width = 0,
      Height = 0,
      WindowStyle = WindowStyle.None,
      ResizeMode = ResizeMode.NoResize,
      ShowInTaskbar = false,
      Visibility = Visibility.Visible,
      Left = -10000,
      Top = -10000,
      Background = System.Windows.Media.Brushes.Transparent,
    };

    window.ContextMenu = menu;
    menu.Closed += (_, _) => window.Close();

    window.Show();
    window.Activate();
    menu.IsOpen = true;
  }

  private void StopLoopsAndListeners()
  {
    UnsubscribeNetworkChanges();
    UnsubscribePowerResume();

    CancellationTokenSource? loopCts;
    CancellationTokenSource? probeCts;
    CancellationTokenSource? debounceCts;
    lock (_gate)
    {
      loopCts = _loopCts;
      _loopCts = null;
      probeCts = _probeCts;
      _probeCts = null;
      debounceCts = _networkDebounceCts;
      _networkDebounceCts = null;
    }

    CancelAndDispose(loopCts);
    CancelAndDispose(probeCts);
    CancelAndDispose(debounceCts);
  }

  private static void CancelAndDispose(CancellationTokenSource? cts)
  {
    if (cts is null)
      return;

    try { cts.Cancel(); } catch { }
    cts.Dispose();
  }

  private void RunOnUiThread(Action action)
  {
    if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
      return;

    if (_dispatcher.CheckAccess())
    {
      action();
    }
    else
    {
      _ = _dispatcher.InvokeAsync(action);
    }
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    StopLoopsAndListeners();
    HideTrayIcon();
    _probe.Dispose();
  }
}
