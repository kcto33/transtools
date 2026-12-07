using System.IO;
using System.Windows;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using WpfBrushes = System.Windows.Media.Brushes;

namespace ScreenTranslator.Windows;

public partial class SettingsWindow
{
  private readonly List<BubbleSkin> _customBubbleSkins = [];
  private string? _bubbleBackgroundImageData;
  private string? _pasteHistoryBackgroundImageData;
  private bool _skinControlsInitialized;
  private bool _updatingSkinSelection;

  private void InitializeSkinControls()
  {
    foreach (var skin in _settings.Settings.CustomBubbleSkins ?? [])
    {
      // Leave malformed saved entries out of the picker without breaking settings.
      if (skin is not null && skin.Appearance is not null && !string.IsNullOrWhiteSpace(skin.Name))
        _customBubbleSkins.Add(BubbleSkinService.CloneSkin(skin));
    }
    SkinNameText.Text = PH_SkinNameText.Text = LocalizationService.GetString("Skin_MySkin", "My skin");
    SkinCombo.SelectionChanged += (_, _) => ApplySelectedSkin(false);
    PH_SkinCombo.SelectionChanged += (_, _) => ApplySelectedSkin(true);
    SaveSkinButton.Click += (_, _) => SaveCustomSkin(false);
    PH_SaveSkinButton.Click += (_, _) => SaveCustomSkin(true);
    ImportSkinButton.Click += async (_, _) => await ImportSkinAsync(false);
    PH_ImportSkinButton.Click += async (_, _) => await ImportSkinAsync(true);
    ExportSkinButton.Click += async (_, _) => await ExportSkinAsync(false);
    PH_ExportSkinButton.Click += async (_, _) => await ExportSkinAsync(true);
    ChooseSkinImageButton.Click += async (_, _) => await ChooseSkinImageAsync(false);
    PH_ChooseSkinImageButton.Click += async (_, _) => await ChooseSkinImageAsync(true);
    ClearSkinImageButton.Click += (_, _) => SetSkinImage(false, null);
    PH_ClearSkinImageButton.Click += (_, _) => SetSkinImage(true, null);
    ImageOpacitySlider.ValueChanged += (_, _) => UpdateBubblePreview();
    PH_ImageOpacitySlider.ValueChanged += (_, _) => UpdatePasteHistoryBubblePreview();
    _skinControlsInitialized = true;
    RefreshSkinChoices();
  }

  private BubbleSettings ReadBubbleAppearance(bool history) => new()
  {
    BackgroundColor = (history ? PH_BgColorText : BgColorText).Text.Trim(),
    TextColor = (history ? PH_TextColorText : TextColorText).Text.Trim(),
    BorderColor = (history ? PH_BorderColorText : BorderColorText).Text.Trim(),
    FontFamily = ((history ? PH_FontFamilyCombo : FontFamilyCombo).SelectedItem as string) ?? "Segoe UI",
    FontSize = (history ? PH_FontSizeSlider : FontSizeSlider).Value,
    CornerRadius = (history ? PH_CornerRadiusSlider : CornerRadiusSlider).Value,
    Padding = (history ? PH_PaddingSlider : PaddingSlider).Value,
    MaxWidthRatio = (history ? PH_MaxWidthSlider : MaxWidthSlider).Value,
    BackgroundImageBase64 = history ? _pasteHistoryBackgroundImageData : _bubbleBackgroundImageData,
    BackgroundImageOpacity = (history ? PH_ImageOpacitySlider : ImageOpacitySlider).Value,
  };

  private void EnsureSkinFont(string fontFamily)
  {
    if (string.IsNullOrWhiteSpace(fontFamily) || _fontFamilies.Contains(fontFamily, StringComparer.OrdinalIgnoreCase))
      return;
    _fontFamilies.Add(fontFamily);
    FontFamilyCombo.Items.Refresh();
    PH_FontFamilyCombo.Items.Refresh();
    LookupFontFamilyCombo.Items.Refresh();
  }

  private void RefreshSkinChoices()
  {
    _updatingSkinSelection = true;
    try
    {
      var skins = BubbleSkinService.GetBuiltInSkins().Concat(_customBubbleSkins).ToList();
      var currentName = LocalizationService.GetString("Skin_Current", "Current custom style");
      SkinCombo.ItemsSource = new[] { new SkinChoice(currentName, null) }
        .Concat(skins.Select(s => new SkinChoice(s.Name, s.Appearance))).ToList();
      PH_SkinCombo.ItemsSource = new[] { new SkinChoice(currentName, null) }
        .Concat(skins.Select(s => new SkinChoice(s.Name, s.Appearance))).ToList();
    }
    finally { _updatingSkinSelection = false; }
    UpdateSkinSelection(false);
    UpdateSkinSelection(true);
  }

  private void UpdateSkinSelection(bool history)
  {
    if (!_skinControlsInitialized || _updatingSkinSelection)
      return;
    var combo = history ? PH_SkinCombo : SkinCombo;
    var appearance = ReadBubbleAppearance(history);
    var match = combo.Items.Cast<SkinChoice>().FirstOrDefault(s =>
      s.Appearance is not null && BubbleSkinService.Matches(s.Appearance, appearance));
    _updatingSkinSelection = true;
    try { combo.SelectedItem = match ?? combo.Items[0]; }
    finally { _updatingSkinSelection = false; }
  }

  private void ApplySelectedSkin(bool history)
  {
    if (_updatingSkinSelection || (history ? PH_SkinCombo : SkinCombo).SelectedItem is not SkinChoice { Appearance: not null } choice)
      return;
    try
    {
      BubbleSkinService.ValidateAppearance(choice.Appearance);
      _updatingSkinSelection = true;
      if (history)
        LoadPasteHistoryBubbleSettings(BubbleSkinService.CloneAppearance(choice.Appearance));
      else
        LoadBubbleSettings(BubbleSkinService.CloneAppearance(choice.Appearance));
      (history ? PH_SkinNameText : SkinNameText).Text = choice.Name;
      SetSkinStatus(history, null);
    }
    catch (Exception ex) { SetSkinStatus(history, SkinErrorMessage(ex), error: true); }
    finally
    {
      _updatingSkinSelection = false;
      UpdateSkinSelection(history);
    }
  }

  private BubbleSkin ReadSkin(bool history) => new()
  {
    Name = (history ? PH_SkinNameText : SkinNameText).Text.Trim(),
    Appearance = ReadBubbleAppearance(history),
  };

  private void SaveCustomSkin(bool history)
  {
    try
    {
      var skin = ReadSkin(history);
      BubbleSkinService.ValidateSkin(skin);
      AddCustomSkin(skin, history);
    }
    catch (Exception ex) { SetSkinStatus(history, SkinErrorMessage(ex), error: true); }
  }

  private void AddCustomSkin(BubbleSkin skin, bool history)
  {
    // Preserve existing skins when importing or saving a duplicate name.
    var names = BubbleSkinService.GetBuiltInSkins().Concat(_customBubbleSkins)
      .Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var originalName = skin.Name;
    for (var suffix = 2; names.Contains(skin.Name); suffix++)
    {
      var ending = $" ({suffix})";
      skin.Name = originalName[..Math.Min(originalName.Length, 60 - ending.Length)] + ending;
    }
    _customBubbleSkins.Add(BubbleSkinService.CloneSkin(skin));
    (history ? PH_SkinNameText : SkinNameText).Text = skin.Name;
    RefreshSkinChoices();
    SetSkinStatus(history, LocalizationService.GetString("Skin_Added", "Skin added. Click Save Settings to keep it."));
  }

  private async Task ImportSkinAsync(bool history)
  {
    var dialog = new Microsoft.Win32.OpenFileDialog
    {
      Title = LocalizationService.GetString("Skin_Import", "Import skin"),
      Filter = LocalizationService.GetString("Skin_FileFilter", "Bubble skin (*.bubble-skin.json)|*.bubble-skin.json|JSON (*.json)|*.json"),
    };
    if (dialog.ShowDialog(this) != true)
      return;
    await RunSkinFileActionAsync(history, async () =>
    {
      var skin = await BubbleSkinService.ImportAsync(dialog.FileName);
      if (history)
        LoadPasteHistoryBubbleSettings(skin.Appearance);
      else
        LoadBubbleSettings(skin.Appearance);
      AddCustomSkin(skin, history);
    });
  }

  private async Task ExportSkinAsync(bool history)
  {
    var skin = ReadSkin(history);
    try { BubbleSkinService.ValidateSkin(skin); }
    catch (Exception ex)
    {
      SetSkinStatus(history, SkinErrorMessage(ex), error: true);
      return;
    }
    var invalidChars = Path.GetInvalidFileNameChars();
    var safeName = string.Concat(skin.Name.Select(c => invalidChars.Contains(c) ? '_' : c));
    var dialog = new Microsoft.Win32.SaveFileDialog
    {
      Title = LocalizationService.GetString("Skin_Export", "Export skin"),
      Filter = LocalizationService.GetString("Skin_FileFilter", "Bubble skin (*.bubble-skin.json)|*.bubble-skin.json|JSON (*.json)|*.json"),
      FileName = safeName + ".bubble-skin.json",
      DefaultExt = ".bubble-skin.json",
      AddExtension = true,
      OverwritePrompt = true,
    };
    if (dialog.ShowDialog(this) != true)
      return;
    await RunSkinFileActionAsync(history, async () =>
    {
      var json = await Task.Run(() => BubbleSkinService.Serialize(skin));
      await File.WriteAllTextAsync(dialog.FileName, json);
      SetSkinStatus(history, LocalizationService.GetString("Skin_Exported", "Skin exported."));
    });
  }

  private async Task ChooseSkinImageAsync(bool history)
  {
    var dialog = new Microsoft.Win32.OpenFileDialog
    {
      Title = LocalizationService.GetString("Skin_ChooseImage", "Background image"),
      Filter = LocalizationService.GetString("Skin_ImageFilter", "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp"),
    };
    if (dialog.ShowDialog(this) != true)
      return;
    await RunSkinFileActionAsync(history, async () =>
    {
      var data = await BubbleSkinService.ImportImageAsync(dialog.FileName);
      SetSkinImage(history, data);
      SetSkinStatus(history, null);
    });
  }

  private void SetSkinImage(bool history, string? data)
  {
    if (history)
    {
      _pasteHistoryBackgroundImageData = data;
      UpdatePasteHistoryBubblePreview();
    }
    else
    {
      _bubbleBackgroundImageData = data;
      UpdateBubblePreview();
    }
  }

  private async Task RunSkinFileActionAsync(bool history, Func<Task> action)
  {
    BubbleSubTabs.IsEnabled = SaveButton.IsEnabled = false;
    try { await action(); }
    catch (OperationCanceledException) { }
    catch (Exception ex) { SetSkinStatus(history, SkinErrorMessage(ex), error: true); }
    finally { BubbleSubTabs.IsEnabled = SaveButton.IsEnabled = true; }
  }

  private void SetSkinStatus(bool history, string? text, bool error = false)
  {
    var status = history ? PH_SkinStatusText : SkinStatusText;
    status.Text = text ?? string.Empty;
    status.Foreground = error ? WpfBrushes.Firebrick : WpfBrushes.DarkGreen;
    status.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
  }

  private static string SkinErrorMessage(Exception ex) => ex.Data["LocalizationKey"] is string key
    ? LocalizationService.GetString(key, ex.Message)
    : ex.Message;

  private sealed record SkinChoice(string Name, BubbleSettings? Appearance);
}
