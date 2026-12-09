using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace ScreenTranslator.Windows;

public partial class SettingsWindow
{
  private static readonly SolidColorBrush NotesHeadingBrush = CreateFrozenNotesBrush(WpfColor.FromRgb(17, 24, 39));
  private static readonly SolidColorBrush NotesBodyBrush = CreateFrozenNotesBrush(WpfColor.FromRgb(55, 65, 81));
  private static readonly SolidColorBrush NotesBulletBrush = CreateFrozenNotesBrush(WpfColor.FromRgb(0, 103, 192));
  private static readonly SolidColorBrush NotesCodeForegroundBrush = CreateFrozenNotesBrush(WpfColor.FromRgb(15, 23, 42));
  private static readonly SolidColorBrush NotesCodeBackgroundBrush = CreateFrozenNotesBrush(WpfColor.FromRgb(232, 238, 245));
  private static readonly WpfFontFamily NotesCodeFontFamily = new("Consolas, Segoe UI");

  private AppUpdateService? _updates;
  private CancellationTokenSource? _updateDownloadCts;
  private bool _updatesClosed;
  private string? _updateUiErrorKey;
  private string? _lastRenderedNotes;
  private Version? _autoExpandedReleaseVersion;
  private bool _autoExpandedCurrentNotes;

  private static SolidColorBrush CreateFrozenNotesBrush(WpfColor color)
  {
    var brush = new SolidColorBrush(color);
    brush.Freeze();
    return brush;
  }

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
    SettingsTabs.SelectedItem = UpdatesTab;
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
    UpdateActionButton.Content = LocalizationService.S(status.Phase == AppUpdatePhase.Ready
      ? "Update_RestartInstall" : "Update_DownloadInstall");
    UpdateProgressBar.Visibility = status.Phase == AppUpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;
    UpdateProgressBar.Value = status.Progress;
    CancelUpdateButton.Visibility = status.Phase == AppUpdatePhase.Downloading ? Visibility.Visible : Visibility.Collapsed;

    RefreshUpdateNotes(status);
  }

  private void RefreshUpdateNotes(AppUpdateStatus status)
  {
    string? notes = null;
    string header = LocalizationService.S("Update_ReleaseNotes");
    var isNewRelease = false;

    if (status.Release is { } release && !string.IsNullOrWhiteSpace(release.Notes))
    {
      notes = release.Notes;
      header = string.Format(
        LocalizationService.GetString("Update_ReleaseNotesVersion", "What's new in v{0}"),
        release.Version);
      isNewRelease = true;
    }
    else if (!string.IsNullOrWhiteSpace(status.LatestNotes))
    {
      notes = status.LatestNotes;
      var displayVersion = status.LatestVersion ?? _updates?.CurrentVersion;
      if (displayVersion is not null)
      {
        header = string.Format(
          LocalizationService.GetString("Update_CurrentVersionNotes", "Release notes (v{0})"),
          displayVersion);
      }
    }
    else if (_updates is not null &&
             AppUpdateService.TryLoadEmbeddedReleaseNotes(_updates.CurrentVersion) is { } embeddedNotes)
    {
      notes = embeddedNotes;
      header = string.Format(
        LocalizationService.GetString("Update_CurrentVersionNotes", "Release notes (v{0})"),
        _updates.CurrentVersion);
    }

    if (string.IsNullOrWhiteSpace(notes))
    {
      _lastRenderedNotes = null;
      UpdateNotesRichText.Inlines.Clear();
      UpdateNotesText.Text = "";
      UpdateNotesExpander.Visibility = Visibility.Collapsed;
      return;
    }

    UpdateNotesExpander.Header = header;
    UpdateNotesExpander.Visibility = Visibility.Visible;

    if (!string.Equals(_lastRenderedNotes, notes, StringComparison.Ordinal))
    {
      _lastRenderedNotes = notes;
      UpdateNotesText.Text = RenderFormattedReleaseNotes(UpdateNotesRichText, notes);
    }

    if (isNewRelease && status.Release is { } newRelease && _autoExpandedReleaseVersion != newRelease.Version)
    {
      _autoExpandedReleaseVersion = newRelease.Version;
      UpdateNotesExpander.IsExpanded = true;
    }
    else if (!isNewRelease && !_autoExpandedCurrentNotes)
    {
      _autoExpandedCurrentNotes = true;
      UpdateNotesExpander.IsExpanded = true;
    }
  }

  internal static string RenderFormattedReleaseNotes(WpfTextBlock target, string markdown)
  {
    target.Inlines.Clear();
    if (string.IsNullOrWhiteSpace(markdown))
      return string.Empty;

    var plain = new System.Text.StringBuilder();
    var rawLines = markdown.Replace("\r\n", "\n").Split('\n');
    var hasRenderedContent = false;
    var pendingBlankLine = false;

    foreach (var rawLine in rawLines)
    {
      var trimmedEnd = rawLine.TrimEnd();
      if (string.IsNullOrWhiteSpace(trimmedEnd))
      {
        if (hasRenderedContent)
          pendingBlankLine = true;
        continue;
      }

      var trimmedStart = trimmedEnd.TrimStart();
      var leadingSpaces = trimmedEnd.Length - trimmedStart.Length;
      var headingLevel = CountLeadingHashes(trimmedStart);

      if (hasRenderedContent)
      {
        target.Inlines.Add(new LineBreak());
        plain.Append('\n');
        if (pendingBlankLine || headingLevel > 0)
        {
          target.Inlines.Add(new Run(" ") { FontSize = 5 });
          target.Inlines.Add(new LineBreak());
          plain.Append('\n');
        }
      }

      pendingBlankLine = false;
      hasRenderedContent = true;

      if (headingLevel > 0)
      {
        var headingText = trimmedStart[headingLevel..].Trim();
        target.Inlines.Add(new Run(headingText)
        {
          FontWeight = FontWeights.SemiBold,
          FontSize = headingLevel <= 2 ? 14 : 13,
          Foreground = NotesHeadingBrush,
        });
        plain.Append(headingText);
        continue;
      }

      if (IsBulletLine(trimmedStart, out var bulletBody))
      {
        var indent = leadingSpaces >= 2 ? "    " : "";
        var symbol = leadingSpaces >= 2 ? "◦ " : "• ";
        if (indent.Length > 0)
        {
          target.Inlines.Add(new Run(indent));
          plain.Append(indent);
        }
        target.Inlines.Add(new Run(symbol)
        {
          Foreground = NotesBulletBrush,
          FontWeight = FontWeights.SemiBold,
        });
        plain.Append(symbol);
        AppendFormattedInlineRuns(target.Inlines, bulletBody, plain);
        continue;
      }

      AppendFormattedInlineRuns(target.Inlines, trimmedStart, plain);
    }

    return plain.ToString();
  }

  private static int CountLeadingHashes(string line)
  {
    var count = 0;
    while (count < line.Length && count < 6 && line[count] == '#')
      count++;
    return count > 0 && count < line.Length && line[count] == ' ' ? count : 0;
  }

  private static bool IsBulletLine(string trimmedStart, out string body)
  {
    if (trimmedStart.Length >= 2 && (trimmedStart[0] == '-' || trimmedStart[0] == '*') && trimmedStart[1] == ' ')
    {
      body = trimmedStart[2..].TrimStart();
      return true;
    }

    body = string.Empty;
    return false;
  }

  private static void AppendFormattedInlineRuns(InlineCollection inlines, string text, System.Text.StringBuilder plain)
  {
    var index = 0;
    while (index < text.Length)
    {
      var nextBold = text.IndexOf("**", index, StringComparison.Ordinal);
      var nextCode = text.IndexOf('`', index);

      var nextToken = -1;
      var isBold = false;
      if (nextBold >= 0 && (nextCode < 0 || nextBold < nextCode))
      {
        nextToken = nextBold;
        isBold = true;
      }
      else if (nextCode >= 0)
      {
        nextToken = nextCode;
      }

      if (nextToken < 0)
      {
        var tail = text[index..];
        inlines.Add(new Run(tail) { Foreground = NotesBodyBrush });
        plain.Append(tail);
        break;
      }

      if (nextToken > index)
      {
        var segment = text[index..nextToken];
        inlines.Add(new Run(segment) { Foreground = NotesBodyBrush });
        plain.Append(segment);
      }

      if (isBold)
      {
        var closeBold = text.IndexOf("**", nextToken + 2, StringComparison.Ordinal);
        if (closeBold < 0)
        {
          var remainder = text[nextToken..];
          inlines.Add(new Run(remainder) { Foreground = NotesBodyBrush });
          plain.Append(remainder);
          break;
        }

        var boldContent = text[(nextToken + 2)..closeBold];
        inlines.Add(new Run(boldContent)
        {
          FontWeight = FontWeights.SemiBold,
          Foreground = NotesHeadingBrush,
        });
        plain.Append(boldContent);
        index = closeBold + 2;
      }
      else
      {
        var closeCode = text.IndexOf('`', nextToken + 1);
        if (closeCode < 0)
        {
          var remainder = text[nextToken..];
          inlines.Add(new Run(remainder) { Foreground = NotesBodyBrush });
          plain.Append(remainder);
          break;
        }

        var codeContent = text[(nextToken + 1)..closeCode];
        inlines.Add(new Run($" {codeContent} ")
        {
          FontFamily = NotesCodeFontFamily,
          FontSize = 12,
          Foreground = NotesCodeForegroundBrush,
          Background = NotesCodeBackgroundBrush,
        });
        plain.Append(codeContent);
        index = closeCode + 1;
      }
    }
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
