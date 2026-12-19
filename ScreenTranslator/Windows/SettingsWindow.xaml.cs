using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Reflection;
using System.Security.Cryptography;
using ScreenTranslator.Interop;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using WpfColor = System.Windows.Media.Color;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WinFormsColorDialog = System.Windows.Forms.ColorDialog;
using WinFormsDialogResult = System.Windows.Forms.DialogResult;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace ScreenTranslator.Windows;

public partial class SettingsWindow : Window
{
  public static readonly DependencyProperty IsRecordingHotkeyProperty =
    DependencyProperty.RegisterAttached(
      "IsRecordingHotkey",
      typeof(bool),
      typeof(SettingsWindow),
      new FrameworkPropertyMetadata(false));

  public static bool GetIsRecordingHotkey(DependencyObject element) =>
    (bool)element.GetValue(IsRecordingHotkeyProperty);

  public static void SetIsRecordingHotkey(DependencyObject element, bool value) =>
    element.SetValue(IsRecordingHotkeyProperty, value);

  private const string DefaultDisplayVersion = "1.0.0";
  private readonly SettingsService _settings;
  private readonly AutoStartService _autoStart = new();
  private readonly Func<string, string?>? _applyHotkey;
  private readonly Func<string, string?>? _applyPasteHistoryHotkey;
  private readonly Func<string, string?>? _applyScreenshotHotkey;
  private readonly Func<string, string?>? _applyPinClickThroughHotkey;
  private readonly Func<string, string?>? _applyFloatingNoteHotkey;
  private readonly Func<string, string?>? _applyLookupHotkey;
  private readonly Func<string, string?>? _applyLookupVoiceHotkey;
  private readonly LookupLatencyTracker _lookupLatency;
  private readonly Action<int>? _updateClipboardHistoryMaxItems;
  private readonly Action<ProxyStatusSettings>? _applyProxyStatusSettings;
  private readonly Action? _suspendHotkeys;
  private readonly Action? _resumeHotkeys;
  private bool _clearKeyRequested;
  private bool _clearYoudaoSecretRequested;
  private string? _existingKeyProtected;
  private string? _existingYoudaoSecretProtected;
  private WpfTextBox? _recordingHotkeyBox;
  private string? _recordingPreviousValue;
  private bool _hotkeysSuspended;

  public System.Windows.Media.ImageSource? BrandIcon => AppIconService.TryGetBrandImage();

  private readonly List<LanguageChoice> _fromLanguages =
  [
    new("auto", "Auto"),
    new("en", "English"),
    new("zh-Hans", "Chinese (Simplified)"),
    new("zh-Hant", "Chinese (Traditional)"),
    new("ja", "Japanese"),
    new("ko", "Korean"),
    new("ru", "Russian"),
    new("th", "Thai"),
    new("vi", "Vietnamese"),
  ];

  private readonly List<LanguageChoice> _toLanguages =
  [
    new("en", "English"),
    new("zh-Hans", "Chinese (Simplified)"),
    new("zh-Hant", "Chinese (Traditional)"),
    new("ja", "Japanese"),
    new("ko", "Korean"),
    new("ru", "Russian"),
    new("th", "Thai"),
    new("vi", "Vietnamese"),
  ];

  private readonly List<ProviderChoice> _providers =
  [
    new("mock", "Mock (offline)"),
    new("youdao", "Youdao"),
    new("deepl", "DeepL"),
    new("google", "Google Translate"),
  ];

  private readonly List<DomainChoice> _youdaoDomains =
  [
    new("general", "general"),
    new("computers", "computers"),
    new("game", "game"),
  ];

  private readonly List<string> _fontFamilies =
  [
    "Segoe UI",
    "Microsoft YaHei",
    "Microsoft YaHei UI",
    "SimSun",
    "SimHei",
    "KaiTi",
    "FangSong",
    "Arial",
    "Consolas",
    "Courier New",
  ];

  public SettingsWindow(
    SettingsService settings,
    Func<string, string?>? applyHotkey = null,
    Func<string, string?>? applyPasteHistoryHotkey = null,
    Func<string, string?>? applyScreenshotHotkey = null,
    Func<string, string?>? applyFloatingNoteHotkey = null,
    Action<int>? updateClipboardHistoryMaxItems = null,
    Action? suspendHotkeys = null,
    Action? resumeHotkeys = null,
    Func<string, string?>? applyLookupHotkey = null,
    Func<string, string?>? applyLookupVoiceHotkey = null)
    : this(
      settings, applyHotkey, applyPasteHistoryHotkey, applyScreenshotHotkey, applyFloatingNoteHotkey,
      updateClipboardHistoryMaxItems, suspendHotkeys, resumeHotkeys, applyLookupHotkey, applyLookupVoiceHotkey, null)
  {
  }

  internal SettingsWindow(
    SettingsService settings,
    Func<string, string?>? applyHotkey,
    Func<string, string?>? applyPasteHistoryHotkey,
    Func<string, string?>? applyScreenshotHotkey,
    Func<string, string?>? applyFloatingNoteHotkey,
    Action<int>? updateClipboardHistoryMaxItems,
    Action? suspendHotkeys,
    Action? resumeHotkeys,
    Func<string, string?>? applyLookupHotkey,
    Func<string, string?>? applyLookupVoiceHotkey,
    LookupLatencyTracker? lookupLatency,
    Func<string, string?>? applyPinClickThroughHotkey = null,
    Action<ProxyStatusSettings>? applyProxyStatusSettings = null)
  {
    InitializeComponent();
    TrySetWindowIcon();
    SourceInitialized += (_, _) => TryApplyWindowChrome();
    _settings = settings;
    _applyHotkey = applyHotkey;
    _applyPasteHistoryHotkey = applyPasteHistoryHotkey;
    _applyScreenshotHotkey = applyScreenshotHotkey;
    _applyPinClickThroughHotkey = applyPinClickThroughHotkey;
    _applyFloatingNoteHotkey = applyFloatingNoteHotkey;
    _applyLookupHotkey = applyLookupHotkey;
    _applyLookupVoiceHotkey = applyLookupVoiceHotkey;
    _lookupLatency = lookupLatency ?? LookupLatencyTracker.ForSettingsPath(settings.SettingsPath);
    _updateClipboardHistoryMaxItems = updateClipboardHistoryMaxItems;
    _applyProxyStatusSettings = applyProxyStatusSettings;
    _suspendHotkeys = suspendHotkeys;
    _resumeHotkeys = resumeHotkeys;
    VersionTextBlock.Text = $"Version {GetDisplayVersion()}";

    InitializeUILanguageControls();
    InitializeProxyStatusControls();
    InitializeProviderControls();
    InitializeLanguageControls();
    InitializeBubbleControls();
    InitializeHotkeyCapture();
    InitializeEventHandlers();

    LoadFromSettings();
    InitializeSkinControls();
    InitializeUpdateControls();
    InitializeOcrModelControls();
  }

  internal static string NormalizeDisplayVersion(string? rawVersion)
  {
    if (string.IsNullOrWhiteSpace(rawVersion))
      return DefaultDisplayVersion;

    var coreVersion = rawVersion.Trim();
    var metadataSeparator = coreVersion.IndexOf('+');
    if (metadataSeparator >= 0)
      coreVersion = coreVersion[..metadataSeparator];

    var prereleaseSeparator = coreVersion.IndexOf('-');
    if (prereleaseSeparator >= 0)
      coreVersion = coreVersion[..prereleaseSeparator];

    if (Version.TryParse(coreVersion, out var parsedVersion))
    {
      var build = parsedVersion.Build >= 0 ? parsedVersion.Build : 0;
      return $"{parsedVersion.Major}.{parsedVersion.Minor}.{build}";
    }

    return DefaultDisplayVersion;
  }

  internal static string NormalizeYoudaoDomain(string? rawDomain)
  {
    if (string.IsNullOrWhiteSpace(rawDomain))
      return "general";

    return rawDomain.Trim().ToLowerInvariant() switch
    {
      "general" => "general",
      "computers" => "computers",
      "game" => "game",
      _ => "general",
    };
  }

  private static string GetDisplayVersion()
  {
    var assembly = typeof(SettingsWindow).Assembly;
    var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    if (!string.IsNullOrWhiteSpace(informationalVersion))
      return NormalizeDisplayVersion(informationalVersion);

    return NormalizeDisplayVersion(assembly.GetName().Version?.ToString());
  }

  private void TrySetWindowIcon()
  {
    AppIconService.ApplyWindowIcon(this);
  }

  private void TryApplyWindowChrome()
  {
    try
    {
      var hwnd = new WindowInteropHelper(this).Handle;
      if (hwnd == IntPtr.Zero)
        return;

      // Blend the Windows 11 native title bar with the light sidebar surface (#F1F3F6 -> BGR 0x00F6F3F1).
      var captionColor = 0x00F6F3F1;
      _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
    }
    catch
    {
      // Best-effort styling on Windows 11+; safely ignored elsewhere.
    }
  }

  private void InitializeUILanguageControls()
  {
    LanguageCombo.ItemsSource = LocalizationService.SupportedLanguages;
    LanguageCombo.DisplayMemberPath = nameof(LanguageInfo.DisplayName);
    LanguageCombo.SelectedValuePath = nameof(LanguageInfo.Code);
  }

  private void InitializeProxyStatusControls()
  {
    ProxyStatusIntervalCombo.DisplayMemberPath = nameof(ProxyIntervalChoice.Label);
    ProxyStatusIntervalCombo.SelectedValuePath = nameof(ProxyIntervalChoice.Seconds);
    ProxyStatusEnabledCheck.Checked += (_, _) => UpdateProxyStatusControlState();
    ProxyStatusEnabledCheck.Unchecked += (_, _) => UpdateProxyStatusControlState();
  }

  private void PopulateProxyStatusIntervals(int currentSeconds)
  {
    var presets = new List<int> { 0, 15, 30, 60, 120, 300 };
    if (!presets.Contains(currentSeconds))
    {
      presets.Add(currentSeconds);
      presets.Sort();
    }

    var manualLabel = LocalizationService.GetString("Settings_ProxyStatus_Interval_Manual", "Manual / network change only");
    var secondsFormat = LocalizationService.GetString("Settings_ProxyStatus_Interval_Seconds", "Every {0}s");
    ProxyStatusIntervalCombo.ItemsSource = presets
      .Select(seconds => new ProxyIntervalChoice(seconds, seconds == 0 ? manualLabel : string.Format(secondsFormat, seconds)))
      .ToList();
  }

  private void UpdateProxyStatusControlState()
  {
    var enabled = ProxyStatusEnabledCheck.IsChecked == true;
    ProxyStatusIntervalCombo.IsEnabled = enabled;
    ProxyStatusNetworkChangeCheck.IsEnabled = enabled;
    ProxyStatusExpectedCountriesText.IsEnabled = enabled;
  }

  private void InitializeProviderControls()
  {
    ProviderCombo.ItemsSource = _providers;
    ProviderCombo.DisplayMemberPath = nameof(ProviderChoice.Name);
    ProviderCombo.SelectedValuePath = nameof(ProviderChoice.Id);
    YoudaoDomainCombo.ItemsSource = _youdaoDomains;
    YoudaoDomainCombo.DisplayMemberPath = nameof(DomainChoice.Name);
    YoudaoDomainCombo.SelectedValuePath = nameof(DomainChoice.Id);
    ProviderCombo.SelectionChanged += (_, _) => LoadProviderFields();
  }

  private void InitializeLanguageControls()
  {
    FromLangCombo.ItemsSource = _fromLanguages;
    FromLangCombo.DisplayMemberPath = nameof(LanguageChoice.Name);
    FromLangCombo.SelectedValuePath = nameof(LanguageChoice.Id);

    ToLangCombo.ItemsSource = _toLanguages;
    ToLangCombo.DisplayMemberPath = nameof(LanguageChoice.Name);
    ToLangCombo.SelectedValuePath = nameof(LanguageChoice.Id);
  }

  private void InitializeHotkeyCapture()
  {
    SettingsTabs.SelectionChanged += (_, e) =>
    {
      if (ReferenceEquals(e.OriginalSource, SettingsTabs))
        CancelHotkeyRecording();
    };
    PreviewMouseDown += (_, e) =>
    {
      if (_recordingHotkeyBox is not null &&
          !IsDescendantOf(e.OriginalSource as DependencyObject, _recordingHotkeyBox))
      {
        CancelHotkeyRecording(clearFocus: true);
      }
    };
    Deactivated += (_, _) => CancelHotkeyRecording();
    Closed += (_, _) => CancelHotkeyRecording();

    foreach (var (box, _) in GetHotkeyFields())
      SetupHotkeyTextBox(box);
  }

  private (WpfTextBox Box, string Label)[] GetHotkeyFields() =>
  [
    (HotkeyText, "Settings_HotkeyTranslate"),
    (PasteHistoryHotkeyText, "Settings_HotkeyPasteHistory"),
    (ScreenshotHotkeyText, "Settings_HotkeyScreenshot"),
    (PinClickThroughHotkeyText, "Settings_HotkeyPinClickThrough"),
    (FloatingNoteHotkeyText, "Settings_HotkeyFloatingNote"),
    (LookupHotkeyText, "Lookup_Config_Hotkey"),
    (LookupVoiceHotkeyText, "Lookup_Config_VoiceHotkey"),
  ];

  private void BeginHotkeyRecording(WpfTextBox textBox)
  {
    if (_recordingHotkeyBox == textBox)
    {
      textBox.Focus();
      return;
    }

    CancelHotkeyRecording(clearFocus: false);

    _recordingHotkeyBox = textBox;
    _recordingPreviousValue = textBox.Text;
    SetIsRecordingHotkey(textBox, true);
    textBox.Text = LocalizationService.GetString("Settings_HotkeyPlaceholder", "Press key combination...");
    textBox.Focus();
    Keyboard.Focus(textBox);

    if (!_hotkeysSuspended)
    {
      _hotkeysSuspended = true;
      _suspendHotkeys?.Invoke();
    }
  }

  private void FinishHotkeyRecording(WpfTextBox textBox, string? newValue, bool clearFocus)
  {
    if (_recordingHotkeyBox != textBox)
      return;

    _recordingHotkeyBox = null;
    var resolvedValue = newValue ?? _recordingPreviousValue;
    _recordingPreviousValue = null;
    SetIsRecordingHotkey(textBox, false);

    if (resolvedValue is not null)
      textBox.Text = resolvedValue;

    if (_hotkeysSuspended)
    {
      _hotkeysSuspended = false;
      _resumeHotkeys?.Invoke();
    }

    if (clearFocus && textBox.IsKeyboardFocused)
      Keyboard.ClearFocus();
  }

  private void CancelHotkeyRecording(bool clearFocus = false)
  {
    if (_recordingHotkeyBox is WpfTextBox active)
      FinishHotkeyRecording(active, newValue: null, clearFocus: clearFocus);
  }

  private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
  {
    var current = source;
    while (current is not null)
    {
      if (ReferenceEquals(current, ancestor))
        return true;

      current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
        ? System.Windows.Media.VisualTreeHelper.GetParent(current)
        : LogicalTreeHelper.GetParent(current);
    }

    return false;
  }

  private void SetupHotkeyTextBox(WpfTextBox textBox)
  {
    textBox.PreviewMouseLeftButtonDown += (_, e) =>
    {
      e.Handled = true;
      BeginHotkeyRecording(textBox);
    };

    textBox.LostKeyboardFocus += (_, _) =>
    {
      if (_recordingHotkeyBox == textBox)
        CancelHotkeyRecording();
    };

    textBox.PreviewKeyDown += (_, e) =>
    {
      var key = e.Key == Key.System ? e.SystemKey : e.Key;

      // Require an explicit user action (click, or Enter/Space while focused) before recording,
      // so tab switches or Tab-key navigation never auto-arm hotkey capture.
      if (_recordingHotkeyBox != textBox)
      {
        if ((key == Key.Enter || key == Key.Space) && Keyboard.Modifiers == ModifierKeys.None)
        {
          e.Handled = true;
          BeginHotkeyRecording(textBox);
        }
        return;
      }

      e.Handled = true;

      // Ignore modifier-only keys
      if (key == Key.LeftCtrl || key == Key.RightCtrl ||
          key == Key.LeftAlt || key == Key.RightAlt ||
          key == Key.LeftShift || key == Key.RightShift ||
          key == Key.LWin || key == Key.RWin ||
          key == Key.System)
      {
        return;
      }

      // ESC to cancel
      if (key == Key.Escape)
      {
        CancelHotkeyRecording(clearFocus: true);
        return;
      }

      // Build hotkey string
      var modifiers = Keyboard.Modifiers;
      var parts = new List<string>();
      
      if ((modifiers & ModifierKeys.Control) != 0)
        parts.Add("Ctrl");
      if ((modifiers & ModifierKeys.Alt) != 0)
        parts.Add("Alt");
      if ((modifiers & ModifierKeys.Shift) != 0)
        parts.Add("Shift");
      if ((modifiers & ModifierKeys.Windows) != 0)
        parts.Add("Win");

      // Require at least one modifier
      if (parts.Count == 0)
      {
        return;
      }

      // Convert key to string
      var keyStr = KeyToString(key);
      if (string.IsNullOrEmpty(keyStr))
      {
        return;
      }

      parts.Add(keyStr);
      var newHotkey = string.Join("+", parts);

      // Check for conflicts with other hotkeys in this app
      var conflictWith = CheckInternalHotkeyConflict(textBox, newHotkey);
      if (!string.IsNullOrEmpty(conflictWith))
      {
        CancelHotkeyRecording(clearFocus: true);
        System.Windows.MessageBox.Show(
          string.Format(LocalizationService.GetString("Msg_HotkeyConflictInternal", "This hotkey conflicts with: {0}"), conflictWith),
          "transtools",
          MessageBoxButton.OK,
          MessageBoxImage.Warning);
        return;
      }

      // Check for conflicts with other applications
      if (!HotkeyService.TestHotkeyAvailable(newHotkey, out var error))
      {
        CancelHotkeyRecording(clearFocus: true);
        System.Windows.MessageBox.Show(
          error,
          "transtools",
          MessageBoxButton.OK,
          MessageBoxImage.Warning);
        return;
      }

      FinishHotkeyRecording(textBox, newHotkey, clearFocus: true);
    };
  }

  private string? CheckInternalHotkeyConflict(System.Windows.Controls.TextBox currentTextBox, string newHotkey)
  {
    foreach (var (box, label) in GetHotkeyFields())
      if (box != currentTextBox && HotkeyService.AreEquivalent(box.Text, newHotkey))
        return LocalizationService.S(label);
    return null;
  }

  private static string KeyToString(Key key)
  {
    return key switch
    {
      // Letters
      >= Key.A and <= Key.Z => key.ToString(),
      
      // Numbers
      >= Key.D0 and <= Key.D9 => key.ToString().Substring(1),
      >= Key.NumPad0 and <= Key.NumPad9 => "Num" + key.ToString().Substring(6),
      
      // Function keys
      >= Key.F1 and <= Key.F24 => key.ToString(),
      
      // Special keys
      Key.Space => "Space",
      Key.Enter or Key.Return => "Enter",
      Key.Tab => "Tab",
      Key.Back => "Backspace",
      Key.Delete => "Delete",
      Key.Insert => "Insert",
      Key.Home => "Home",
      Key.End => "End",
      Key.PageUp => "PageUp",
      Key.PageDown => "PageDown",
      Key.Up => "Up",
      Key.Down => "Down",
      Key.Left => "Left",
      Key.Right => "Right",
      Key.PrintScreen => "PrintScreen",
      Key.Pause => "Pause",
      Key.Scroll => "ScrollLock",
      Key.NumLock => "NumLock",
      Key.CapsLock => "CapsLock",
      
      // Punctuation
      Key.OemTilde => "`",
      Key.OemMinus => "-",
      Key.OemPlus => "=",
      Key.OemOpenBrackets => "[",
      Key.OemCloseBrackets => "]",
      Key.OemPipe => "\\",
      Key.OemSemicolon => ";",
      Key.OemQuotes => "'",
      Key.OemComma => ",",
      Key.OemPeriod => ".",
      Key.OemQuestion => "/",
      
      // Numpad
      Key.Multiply => "Num*",
      Key.Add => "Num+",
      Key.Subtract => "Num-",
      Key.Divide => "Num/",
      Key.Decimal => "Num.",
      
      _ => string.Empty
    };
  }

  private void InitializeBubbleControls()
  {
    // Font family combo
    FontFamilyCombo.ItemsSource = _fontFamilies;

    // Slider value changed handlers
    FontSizeSlider.ValueChanged += (_, _) => UpdateBubblePreview();
    CornerRadiusSlider.ValueChanged += (_, _) => UpdateBubblePreview();
    PaddingSlider.ValueChanged += (_, _) => UpdateBubblePreview();
    MaxWidthSlider.ValueChanged += (_, _) => UpdateBubblePreview();

    // Color text changed handlers
    BgColorText.TextChanged += (_, _) => UpdateColorPreview(BgColorText, BgColorPreview);
    TextColorText.TextChanged += (_, _) => UpdateColorPreview(TextColorText, TextColorPreview);
    BorderColorText.TextChanged += (_, _) => UpdateColorPreview(BorderColorText, BorderColorPreview);

    BgColorText.LostFocus += (_, _) => UpdateBubblePreview();
    TextColorText.LostFocus += (_, _) => UpdateBubblePreview();
    BorderColorText.LostFocus += (_, _) => UpdateBubblePreview();
    FontFamilyCombo.SelectionChanged += (_, _) => UpdateBubblePreview();

    // Color preview click to open color picker
    BgColorPreview.MouseLeftButtonDown += (_, _) => ShowColorPicker(BgColorText, BgColorPreview, UpdateBubblePreview);
    TextColorPreview.MouseLeftButtonDown += (_, _) => ShowColorPicker(TextColorText, TextColorPreview, UpdateBubblePreview);
    BorderColorPreview.MouseLeftButtonDown += (_, _) => ShowColorPicker(BorderColorText, BorderColorPreview, UpdateBubblePreview);

    // Paste history bubble controls
    PH_FontFamilyCombo.ItemsSource = _fontFamilies;
    LookupFontFamilyCombo.ItemsSource = _fontFamilies;
    LookupFontFamilyCombo.SelectionChanged += (_, _) => UpdateLookupBubblePreview();

    PH_FontSizeSlider.ValueChanged += (_, _) => UpdatePasteHistoryBubblePreview();
    PH_CornerRadiusSlider.ValueChanged += (_, _) => UpdatePasteHistoryBubblePreview();
    PH_PaddingSlider.ValueChanged += (_, _) => UpdatePasteHistoryBubblePreview();
    PH_MaxWidthSlider.ValueChanged += (_, _) => UpdatePasteHistoryBubblePreview();

    PH_BgColorText.TextChanged += (_, _) => UpdateColorPreview(PH_BgColorText, PH_BgColorPreview);
    PH_TextColorText.TextChanged += (_, _) => UpdateColorPreview(PH_TextColorText, PH_TextColorPreview);
    PH_BorderColorText.TextChanged += (_, _) => UpdateColorPreview(PH_BorderColorText, PH_BorderColorPreview);

    PH_BgColorText.LostFocus += (_, _) => UpdatePasteHistoryBubblePreview();
    PH_TextColorText.LostFocus += (_, _) => UpdatePasteHistoryBubblePreview();
    PH_BorderColorText.LostFocus += (_, _) => UpdatePasteHistoryBubblePreview();
    PH_FontFamilyCombo.SelectionChanged += (_, _) => UpdatePasteHistoryBubblePreview();

    PH_BgColorPreview.MouseLeftButtonDown += (_, _) => ShowColorPicker(PH_BgColorText, PH_BgColorPreview, UpdatePasteHistoryBubblePreview);
    PH_TextColorPreview.MouseLeftButtonDown += (_, _) => ShowColorPicker(PH_TextColorText, PH_TextColorPreview, UpdatePasteHistoryBubblePreview);
    PH_BorderColorPreview.MouseLeftButtonDown += (_, _) => ShowColorPicker(PH_BorderColorText, PH_BorderColorPreview, UpdatePasteHistoryBubblePreview);
  }

  private void InitializeEventHandlers()
  {
    // Clipboard history slider handler
    ClipboardHistorySlider.ValueChanged += (_, _) => UpdateClipboardHistoryLabel();
    LookupFontSize.ValueChanged += (_, _) => UpdateLookupBubbleLabels();
    LookupPadding.ValueChanged += (_, _) => UpdateLookupBubbleLabels();
    LookupWidth.ValueChanged += (_, _) => UpdateLookupBubbleLabels();
    LongWheelNotchesSlider.ValueChanged += (_, _) => UpdateLongScreenshotLabels();
    LongFrameIntervalSlider.ValueChanged += (_, _) => UpdateLongScreenshotLabels();
    LongMaxFramesSlider.ValueChanged += (_, _) => UpdateLongScreenshotLabels();
    LongMaxHeightSlider.ValueChanged += (_, _) => UpdateLongScreenshotLabels();
    LongNoChangeThresholdSlider.ValueChanged += (_, _) => UpdateLongScreenshotLabels();
    LongNoChangeCountSlider.ValueChanged += (_, _) => UpdateLongScreenshotLabels();

    // API Key handlers
    ShowKeyCheck.Checked += (_, _) => SetKeyVisibility(true);
    ShowKeyCheck.Unchecked += (_, _) => SetKeyVisibility(false);
    KeyPassword.PasswordChanged += (_, _) => _clearKeyRequested = false;
    KeyText.TextChanged += (_, _) => _clearKeyRequested = false;
    ClearKeyButton.Click += (_, _) =>
    {
      KeyPassword.Password = string.Empty;
      KeyText.Text = string.Empty;
      _clearKeyRequested = true;
    };

    // Youdao secret handlers
    YoudaoShowSecretCheck.Checked += (_, _) => SetYoudaoSecretVisibility(true);
    YoudaoShowSecretCheck.Unchecked += (_, _) => SetYoudaoSecretVisibility(false);
    YoudaoSecretPassword.PasswordChanged += (_, _) => _clearYoudaoSecretRequested = false;
    YoudaoSecretText.TextChanged += (_, _) => _clearYoudaoSecretRequested = false;
    YoudaoClearSecretButton.Click += (_, _) =>
    {
      YoudaoSecretPassword.Password = string.Empty;
      YoudaoSecretText.Text = string.Empty;
      _clearYoudaoSecretRequested = true;
      YoudaoSecretHint.Visibility = Visibility.Collapsed;
    };

    // Button handlers
    SaveButton.Click += (_, _) => Save();
    ResetBubbleButton.Click += (_, _) => ResetBubbleSettings();
    ResetPasteHistoryBubbleButton.Click += (_, _) => ResetPasteHistoryBubbleSettings();

    // Screenshot save path browse button
    BrowseSavePathButton.Click += (_, _) => BrowseSavePath();
    BrowseNotePathButton.Click += (_, _) => BrowseNotePath();

    LookupResetCurrencyButton.Click += (_, _) =>
    {
      var lookup = _settings.Settings.Lookup;
      lookup.PreferredCurrency = LookupSettings.DefaultCurrency;
      lookup.PendingCurrency = null;
      lookup.PendingCurrencyCount = 0;
      _settings.Save();
      RefreshLookupInsights();
    };
    LookupClearMetricsButton.Click += (_, _) =>
    {
      _lookupLatency.Clear();
      RefreshLookupInsights();
    };
  }

  private void BrowseSavePath()
  {
    var dialog = new System.Windows.Forms.FolderBrowserDialog
    {
      Description = LocalizationService.GetString("Settings_SelectSavePath", "Select screenshot save folder"),
      ShowNewFolderButton = true
    };

    if (!string.IsNullOrWhiteSpace(ScreenshotSavePathText.Text) &&
        System.IO.Directory.Exists(ScreenshotSavePathText.Text))
    {
      dialog.SelectedPath = ScreenshotSavePathText.Text;
    }
    else
    {
      dialog.SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    }

    if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
    {
      ScreenshotSavePathText.Text = dialog.SelectedPath;
    }
  }

  private void BrowseNotePath()
  {
    var dialog = new System.Windows.Forms.FolderBrowserDialog
    {
      Description = LocalizationService.GetString("Settings_SelectNoteSavePath", "Select note save folder"),
      ShowNewFolderButton = true
    };

    if (!string.IsNullOrWhiteSpace(NoteSavePathText.Text) &&
        System.IO.Directory.Exists(NoteSavePathText.Text))
    {
      dialog.SelectedPath = NoteSavePathText.Text;
    }
    else
    {
      dialog.SelectedPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "transtools",
        "notes");
    }

    if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
    {
      NoteSavePathText.Text = dialog.SelectedPath;
    }
  }

  private void LoadFromSettings()
  {
    // General settings
    AutoStartCheck.IsChecked = _autoStart.IsEnabled();
    _settings.Settings.ProxyStatus ??= new ProxyStatusSettings();
    var proxyStatus = _settings.Settings.ProxyStatus;
    var normalizedInterval = ProxyStatusSettings.NormalizeRefreshIntervalSeconds(proxyStatus.RefreshIntervalSeconds);
    PopulateProxyStatusIntervals(normalizedInterval);
    ProxyStatusEnabledCheck.IsChecked = proxyStatus.Enabled;
    ProxyStatusIntervalCombo.SelectedValue = normalizedInterval;
    ProxyStatusNetworkChangeCheck.IsChecked = proxyStatus.RefreshOnNetworkChange;
    ProxyStatusExpectedCountriesText.Text = ProxyStatusSettings.NormalizeExpectedCountries(proxyStatus.ExpectedCountries);
    UpdateProxyStatusControlState();
    HotkeyText.Text = string.IsNullOrWhiteSpace(_settings.Settings.Hotkey) ? "Ctrl+Alt+T" : _settings.Settings.Hotkey;
    PasteHistoryHotkeyText.Text = string.IsNullOrWhiteSpace(_settings.Settings.PasteHistoryHotkey)
      ? "Ctrl+Shift+V"
      : _settings.Settings.PasteHistoryHotkey;
    ScreenshotHotkeyText.Text = string.IsNullOrWhiteSpace(_settings.Settings.ScreenshotHotkey)
      ? "Ctrl+Alt+S"
      : _settings.Settings.ScreenshotHotkey;
    PinClickThroughHotkeyText.Text = string.IsNullOrWhiteSpace(_settings.Settings.PinClickThroughHotkey)
      ? "Ctrl+Alt+P"
      : _settings.Settings.PinClickThroughHotkey;
    FloatingNoteHotkeyText.Text = string.IsNullOrWhiteSpace(_settings.Settings.FloatingNoteHotkey)
      ? "Ctrl+Alt+N"
      : _settings.Settings.FloatingNoteHotkey;
    LoadLookupFields();
    ClipboardHistorySlider.Value = Math.Clamp(_settings.Settings.ClipboardHistoryMaxItems, 1, 20);
    UpdateClipboardHistoryLabel();
    FromLangCombo.SelectedValue = string.IsNullOrWhiteSpace(_settings.Settings.DefaultFrom) ? "auto" : _settings.Settings.DefaultFrom;
    ToLangCombo.SelectedValue = string.IsNullOrWhiteSpace(_settings.Settings.DefaultTo) ? "zh-Hans" : _settings.Settings.DefaultTo;

    // UI Language
    var currentLang = string.IsNullOrWhiteSpace(_settings.Settings.Language)
      ? LocalizationService.Instance.CurrentLanguage
      : _settings.Settings.Language;
    LanguageCombo.SelectedValue = currentLang;

    // Screenshot settings
    ScreenshotAutoCopyCheck.IsChecked = _settings.Settings.ScreenshotAutoCopy;
    ScreenshotAutoSaveCheck.IsChecked = _settings.Settings.ScreenshotAutoSave;
    ScreenshotSavePathText.Text = _settings.Settings.ScreenshotSavePath ?? "";
    ScreenshotFileNameFormatText.Text = string.IsNullOrWhiteSpace(_settings.Settings.ScreenshotFileNameFormat)
      ? "Screenshot_{0:yyyyMMdd_HHmmss}"
      : _settings.Settings.ScreenshotFileNameFormat;
    _settings.Settings.FloatingNotes ??= new FloatingNoteSettings();
    NoteSavePathText.Text = _settings.Settings.FloatingNotes.SaveDirectory ?? "";

    _settings.Settings.LongScreenshot ??= new LongScreenshotSettings();
    var longSettings = _settings.Settings.LongScreenshot;
    LongWheelNotchesSlider.Value = Math.Clamp(longSettings.WheelNotchesPerStep, 1, 12);
    LongFrameIntervalSlider.Value = Math.Clamp(longSettings.FrameIntervalMs, 100, 2000);
    LongMaxFramesSlider.Value = Math.Clamp(longSettings.MaxFrames, 20, 500);
    LongMaxHeightSlider.Value = Math.Clamp(longSettings.MaxTotalHeightPx, 5000, 200000);
    LongNoChangeThresholdSlider.Value = Math.Clamp(longSettings.NoChangeDiffThresholdPercent, 0.1, 10.0);
    LongNoChangeCountSlider.Value = Math.Clamp(longSettings.NoChangeConsecutiveCount, 2, 10);
    UpdateLongScreenshotLabels();

    // Provider settings
    ProviderCombo.SelectedValue = _settings.Settings.ActiveProviderId;
    LoadProviderFields();

    // Bubble settings
    LoadBubbleSettings();

    // Paste history bubble settings
    LoadPasteHistoryBubbleSettings();
  }

  private void LoadBubbleSettings(BubbleSettings? appearance = null)
  {
    var bubble = appearance ?? _settings.Settings.Bubble ?? new BubbleSettings();
    _bubbleBackgroundImageData = bubble.BackgroundImageBase64;
    ImageOpacitySlider.Value = double.IsFinite(bubble.BackgroundImageOpacity) ? bubble.BackgroundImageOpacity : 1;
    EnsureSkinFont(bubble.FontFamily);

    BgColorText.Text = bubble.BackgroundColor;
    TextColorText.Text = bubble.TextColor;
    BorderColorText.Text = bubble.BorderColor;

    var fontIndex = _fontFamilies.FindIndex(f => f.Equals(bubble.FontFamily, StringComparison.OrdinalIgnoreCase));
    FontFamilyCombo.SelectedIndex = fontIndex >= 0 ? fontIndex : 0;

    FontSizeSlider.Value = bubble.FontSize;
    CornerRadiusSlider.Value = bubble.CornerRadius;
    PaddingSlider.Value = bubble.Padding;
    MaxWidthSlider.Value = bubble.MaxWidthRatio;

    UpdateColorPreview(BgColorText, BgColorPreview);
    UpdateColorPreview(TextColorText, TextColorPreview);
    UpdateColorPreview(BorderColorText, BorderColorPreview);
    UpdateBubblePreview();
  }

  private void UpdateColorPreview(System.Windows.Controls.TextBox textBox, System.Windows.Controls.Border preview)
  {
    try
    {
      var color = (WpfColor)WpfColorConverter.ConvertFromString(textBox.Text);
      preview.Background = new System.Windows.Media.SolidColorBrush(color);
    }
    catch
    {
      preview.Background = WpfBrushes.Transparent;
    }
  }

  private void ShowColorPicker(System.Windows.Controls.TextBox textBox, System.Windows.Controls.Border preview, Action updatePreview)
  {
    using var dialog = new WinFormsColorDialog
    {
      FullOpen = true,
      AnyColor = true
    };

    // Try to set initial color from current text
    try
    {
      var currentColor = (WpfColor)WpfColorConverter.ConvertFromString(textBox.Text);
      dialog.Color = System.Drawing.Color.FromArgb(currentColor.A, currentColor.R, currentColor.G, currentColor.B);
    }
    catch
    {
      // Ignore if current color is invalid
    }

    if (dialog.ShowDialog() == WinFormsDialogResult.OK)
    {
      var selectedColor = dialog.Color;
      // Format as #AARRGGBB if alpha != 255, otherwise #RRGGBB
      if (selectedColor.A == 255)
      {
        textBox.Text = $"#{selectedColor.R:X2}{selectedColor.G:X2}{selectedColor.B:X2}";
      }
      else
      {
        textBox.Text = $"#{selectedColor.A:X2}{selectedColor.R:X2}{selectedColor.G:X2}{selectedColor.B:X2}";
      }
      UpdateColorPreview(textBox, preview);
      updatePreview();
    }
  }

  private void UpdateBubblePreview()
  {
    // Update labels
    FontSizeLabel.Text = $"{FontSizeSlider.Value:F0} px";
    CornerRadiusLabel.Text = $"{CornerRadiusSlider.Value:F0} px";
    PaddingLabel.Text = $"{PaddingSlider.Value:F0} px";
    MaxWidthLabel.Text = $"{MaxWidthSlider.Value:P0}";
    ImageOpacityLabel.Text = $"{ImageOpacitySlider.Value:P0}";
    ImageOpacitySlider.IsEnabled = ClearSkinImageButton.IsEnabled = !string.IsNullOrEmpty(_bubbleBackgroundImageData);

    // Update preview
    try
    {
      var textColor = (WpfColor)WpfColorConverter.ConvertFromString(TextColorText.Text);
      var borderColor = (WpfColor)WpfColorConverter.ConvertFromString(BorderColorText.Text);

      BubblePreview.Background = BubbleSkinService.CreateBackground(ReadBubbleAppearance(false));
      BubblePreview.BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor);
      BubblePreview.BorderThickness = new Thickness(1);
      BubblePreview.CornerRadius = new CornerRadius(CornerRadiusSlider.Value);
      BubblePreview.Padding = new Thickness(PaddingSlider.Value);

      BubblePreviewText.Foreground = new System.Windows.Media.SolidColorBrush(textColor);
      BubblePreviewText.FontSize = FontSizeSlider.Value;

      if (FontFamilyCombo.SelectedItem is string fontFamily)
      {
        BubblePreviewText.FontFamily = BubbleSkinService.CreateFontFamily(fontFamily);
      }
    }
    catch
    {
      // Ignore invalid color values
    }
    UpdateLookupBubblePreview();
    UpdateSkinSelection(false);
  }

  private void ResetBubbleSettings()
  {
    LoadBubbleSettings(new BubbleSettings());
  }

  private void LoadPasteHistoryBubbleSettings(BubbleSettings? appearance = null)
  {
    var bubble = appearance ?? _settings.Settings.PasteHistoryBubble ?? new BubbleSettings();
    _pasteHistoryBackgroundImageData = bubble.BackgroundImageBase64;
    PH_ImageOpacitySlider.Value = double.IsFinite(bubble.BackgroundImageOpacity) ? bubble.BackgroundImageOpacity : 1;
    EnsureSkinFont(bubble.FontFamily);

    PH_BgColorText.Text = bubble.BackgroundColor;
    PH_TextColorText.Text = bubble.TextColor;
    PH_BorderColorText.Text = bubble.BorderColor;

    var fontIndex = _fontFamilies.FindIndex(f => f.Equals(bubble.FontFamily, StringComparison.OrdinalIgnoreCase));
    PH_FontFamilyCombo.SelectedIndex = fontIndex >= 0 ? fontIndex : 0;

    PH_FontSizeSlider.Value = bubble.FontSize;
    PH_CornerRadiusSlider.Value = bubble.CornerRadius;
    PH_PaddingSlider.Value = bubble.Padding;
    PH_MaxWidthSlider.Value = bubble.MaxWidthRatio;

    UpdateColorPreview(PH_BgColorText, PH_BgColorPreview);
    UpdateColorPreview(PH_TextColorText, PH_TextColorPreview);
    UpdateColorPreview(PH_BorderColorText, PH_BorderColorPreview);
    UpdatePasteHistoryBubblePreview();
  }

  private void UpdatePasteHistoryBubblePreview()
  {
    // Update labels
    PH_FontSizeLabel.Text = $"{PH_FontSizeSlider.Value:F0} px";
    PH_CornerRadiusLabel.Text = $"{PH_CornerRadiusSlider.Value:F0} px";
    PH_PaddingLabel.Text = $"{PH_PaddingSlider.Value:F0} px";
    PH_MaxWidthLabel.Text = $"{PH_MaxWidthSlider.Value:P0}";
    PH_ImageOpacityLabel.Text = $"{PH_ImageOpacitySlider.Value:P0}";
    PH_ImageOpacitySlider.IsEnabled = PH_ClearSkinImageButton.IsEnabled = !string.IsNullOrEmpty(_pasteHistoryBackgroundImageData);

    // Update preview
    try
    {
      var textColor = (WpfColor)WpfColorConverter.ConvertFromString(PH_TextColorText.Text);
      var borderColor = (WpfColor)WpfColorConverter.ConvertFromString(PH_BorderColorText.Text);

      PH_BubblePreview.Background = BubbleSkinService.CreateBackground(ReadBubbleAppearance(true));
      PH_BubblePreview.BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor);
      PH_BubblePreview.BorderThickness = new Thickness(1);
      PH_BubblePreview.CornerRadius = new CornerRadius(PH_CornerRadiusSlider.Value);
      PH_BubblePreview.Padding = new Thickness(PH_PaddingSlider.Value);

      PH_BubblePreviewText.Foreground = new System.Windows.Media.SolidColorBrush(textColor);
      PH_BubblePreviewText.FontSize = PH_FontSizeSlider.Value;

      if (PH_FontFamilyCombo.SelectedItem is string fontFamily)
      {
        PH_BubblePreviewText.FontFamily = BubbleSkinService.CreateFontFamily(fontFamily);
      }
    }
    catch
    {
      // Ignore invalid color values
    }
    UpdateSkinSelection(true);
  }

  private void ResetPasteHistoryBubbleSettings()
  {
    LoadPasteHistoryBubbleSettings(new BubbleSettings());
  }

  private void LoadProviderFields()
  {
    var providerId = (ProviderCombo.SelectedValue as string) ?? _settings.Settings.ActiveProviderId;
    if (!_settings.Settings.Providers.TryGetValue(providerId, out var ps))
      ps = new ProviderSettings();

    EndpointText.Text = ps.Endpoint ?? string.Empty;
    RegionText.Text = ps.Region ?? string.Empty;

    YoudaoAppIdText.Text = ps.AppId ?? string.Empty;
    YoudaoDomainCombo.SelectedValue = NormalizeYoudaoDomain(ps.Domain);

    // Do not auto-fill the key; user can paste/update.
    KeyPassword.Password = string.Empty;
    KeyText.Text = string.Empty;

    YoudaoSecretPassword.Password = string.Empty;
    YoudaoSecretText.Text = string.Empty;

    _existingKeyProtected = ps.KeyProtected;
    _existingYoudaoSecretProtected = ps.AppSecretProtected;
    YoudaoSecretHint.Visibility = string.IsNullOrWhiteSpace(ps.AppSecretProtected) ? Visibility.Collapsed : Visibility.Visible;

    ApplyProviderVisibility(providerId);
  }

  private void LoadLookupFields()
  {
    var lookup = _settings.Settings.Lookup;
    LookupHotkeyText.Text = LookupSettings.GetHotkey(lookup.Hotkey, LookupSettings.DefaultHotkey);
    LookupVoiceHotkeyText.Text = LookupSettings.GetHotkey(lookup.VoiceHotkey, LookupSettings.DefaultVoiceHotkey);
    LookupEndpointText.Text = string.IsNullOrWhiteSpace(lookup.Endpoint) ? LookupSettings.DefaultEndpoint : lookup.Endpoint;
    LookupModelText.Text = string.IsNullOrWhiteSpace(lookup.Model) ? LookupSettings.DefaultModel : lookup.Model;
    LookupQuickModelText.Text = lookup.QuickModel ?? string.Empty;
    LookupSpeechModelText.Text = string.IsNullOrWhiteSpace(lookup.SpeechModel) ? LookupSettings.DefaultSpeechModel : lookup.SpeechModel;
    LookupKeyPassword.Password = string.Empty;
    ClearLookupKey.IsChecked = false;
    ClearLookupKey.Visibility = string.IsNullOrWhiteSpace(lookup.KeyProtected) ? Visibility.Collapsed : Visibility.Visible;
    var lookupFont = !string.IsNullOrWhiteSpace(lookup.FontFamily)
      ? lookup.FontFamily
      : _settings.Settings.Bubble?.FontFamily ?? "Segoe UI";
    EnsureSkinFont(lookupFont);
    var lookupFontIndex = _fontFamilies.FindIndex(f => f.Equals(lookupFont, StringComparison.OrdinalIgnoreCase));
    LookupFontFamilyCombo.SelectedIndex = lookupFontIndex >= 0 ? lookupFontIndex : 0;
    LookupFontSize.Value = lookup.FontSize;
    LookupPadding.Value = lookup.Padding;
    LookupWidth.Value = lookup.MaxWidth;
    UpdateLookupBubbleLabels();
    RefreshLookupInsights();
  }

  private void RefreshLookupInsights()
  {
    var lookup = _settings.Settings.Lookup;
    var chinese = LocalizationService.Instance.CurrentLanguage == "zh-CN";
    var preferred = LookupCurrency.IsCode(lookup.PreferredCurrency)
      ? lookup.PreferredCurrency
      : LookupSettings.DefaultCurrency;
    var preferredName = LookupCurrency.GetName(preferred, chinese);
    LookupPreferredCurrencyText.Text = $"{preferred} ({preferredName})";

    var summaries = _lookupLatency.GetSummaries();
    if (summaries.All(s => s.Count == 0))
    {
      LookupLatencyStatsText.Text = LocalizationService.GetString(
        "Lookup_Config_LatencyEmpty",
        "尚无查询记录。使用万物查询后将按输入方式统计首句耗时与 2 秒达标率。");
      return;
    }

    var lines = new List<string>(summaries.Count);
    foreach (var s in summaries)
    {
      var labelKey = s.Kind switch
      {
        LookupInputKind.SelectedText => "Lookup_Latency_SelectedText",
        LookupInputKind.SingleScreenshot => "Lookup_Latency_SingleScreenshot",
        _ => "Lookup_Latency_MultiRegion",
      };
      var label = LocalizationService.GetString(labelKey, s.Kind.ToString());
      if (s.Count == 0)
      {
        var noData = LocalizationService.GetString("Lookup_Latency_NoSamples", "暂无样本");
        lines.Add($"{label}：{noData}");
      }
      else
      {
        var fmt = LocalizationService.GetString(
          "Lookup_Latency_RowFormat",
          "{0}：{1} 次 | 均值 {2:F0} ms | 最近 {3} ms | ≤2s 达标 {4:F1}%");
        lines.Add(string.Format(fmt, label, s.Count, s.AverageMs, s.LastMs, s.PassRatePercent));
      }
    }

    LookupLatencyStatsText.Text = string.Join(Environment.NewLine, lines);
  }

  private static void ShowSettingsWarning(string message) =>
    System.Windows.MessageBox.Show(message, "transtools", MessageBoxButton.OK, MessageBoxImage.Warning);

  private bool Save(bool forUpdate = false)
  {
    CancelHotkeyRecording();

    var bubbleAppearance = ReadBubbleAppearance(false);
    var pasteHistoryAppearance = ReadBubbleAppearance(true);
    try
    {
      BubbleSkinService.ValidateAppearance(bubbleAppearance);
      BubbleSkinService.ValidateAppearance(pasteHistoryAppearance);
    }
    catch (Exception ex)
    {
      System.Windows.MessageBox.Show(ex.Message, "transtools", MessageBoxButton.OK, MessageBoxImage.Warning);
      return false;
    }

    // Validate hotkey
    var hotkeyValue = (HotkeyText.Text ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(hotkeyValue))
      hotkeyValue = "Ctrl+Alt+T";

    var pasteHotkeyValue = (PasteHistoryHotkeyText.Text ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(pasteHotkeyValue))
      pasteHotkeyValue = "Ctrl+Shift+V";

    var screenshotHotkeyValue = (ScreenshotHotkeyText.Text ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(screenshotHotkeyValue))
      screenshotHotkeyValue = "Ctrl+Alt+S";

    var pinClickThroughHotkeyValue = (PinClickThroughHotkeyText.Text ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(pinClickThroughHotkeyValue))
      pinClickThroughHotkeyValue = "Ctrl+Alt+P";

    var floatingNoteHotkeyValue = (FloatingNoteHotkeyText.Text ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(floatingNoteHotkeyValue))
      floatingNoteHotkeyValue = "Ctrl+Alt+N";

    var lookup = _settings.Settings.Lookup;
    var lookupHotkey = LookupSettings.GetHotkey(LookupHotkeyText.Text, LookupSettings.DefaultHotkey);
    var voiceHotkey = LookupSettings.GetHotkey(LookupVoiceHotkeyText.Text, LookupSettings.DefaultVoiceHotkey);
    var hotkeys = new[]
    {
      (Value: hotkeyValue, Previous: _settings.Settings.Hotkey, Apply: _applyHotkey, Error: "Msg_HotkeyApplyFailed"),
      (Value: pasteHotkeyValue, Previous: _settings.Settings.PasteHistoryHotkey, Apply: _applyPasteHistoryHotkey, Error: "Msg_PasteHotkeyApplyFailed"),
      (Value: screenshotHotkeyValue, Previous: _settings.Settings.ScreenshotHotkey, Apply: _applyScreenshotHotkey, Error: "Msg_ScreenshotHotkeyApplyFailed"),
      (Value: pinClickThroughHotkeyValue, Previous: _settings.Settings.PinClickThroughHotkey, Apply: _applyPinClickThroughHotkey, Error: "Msg_PinClickThroughHotkeyApplyFailed"),
      (Value: floatingNoteHotkeyValue, Previous: _settings.Settings.FloatingNoteHotkey, Apply: _applyFloatingNoteHotkey, Error: "Msg_FloatingNoteHotkeyApplyFailed"),
      (Value: lookupHotkey, Previous: lookup.Hotkey, Apply: _applyLookupHotkey, Error: "Lookup_ApplyShortcutFailed"),
      (Value: voiceHotkey, Previous: lookup.VoiceHotkey, Apply: _applyLookupVoiceHotkey, Error: "Lookup_ApplyShortcutFailed"),
    };
    if (hotkeys.Select((item, index) => hotkeys.Take(index).Any(other =>
          HotkeyService.AreEquivalent(item.Value, other.Value))).Any(conflict => conflict))
    {
      ShowSettingsWarning(LocalizationService.S("Msg_HotkeyConflictAllDifferent"));
      return false;
    }

    var lookupEndpoint = LookupEndpointText.Text.Trim();
    if (lookupEndpoint.Length == 0)
      lookupEndpoint = LookupSettings.DefaultEndpoint;
    var lookupKey = ClearLookupKey.IsChecked == true ? null : lookup.KeyProtected;
    try
    {
      QwenLookupClient.GetCompletionUri(lookupEndpoint);
      if (!string.IsNullOrWhiteSpace(LookupKeyPassword.Password))
        lookupKey = SecretProtector.ProtectString(LookupKeyPassword.Password.Trim());
    }
    catch (LookupException ex)
    {
      ShowSettingsWarning(LocalizationService.S(ex.MessageKey));
      return false;
    }
    catch (CryptographicException)
    {
      ShowSettingsWarning(LocalizationService.S("Lookup_KeySaveFailed"));
      return false;
    }

    foreach (var (value, previous, apply, errorKey) in hotkeys)
    {
      if (value == previous)
        continue;

      var error = apply?.Invoke(value);
      if (!string.IsNullOrWhiteSpace(error))
      {
        _suspendHotkeys?.Invoke();
        _resumeHotkeys?.Invoke();
        ShowSettingsWarning(string.Format(LocalizationService.S(errorKey), error));
        return false;
      }
    }

    // Save general settings
    _settings.Settings.Hotkey = hotkeyValue;
    _settings.Settings.PasteHistoryHotkey = pasteHotkeyValue;
    _settings.Settings.ScreenshotHotkey = screenshotHotkeyValue;
    _settings.Settings.PinClickThroughHotkey = pinClickThroughHotkeyValue;
    _settings.Settings.FloatingNoteHotkey = floatingNoteHotkeyValue;
    lookup.Hotkey = lookupHotkey;
    lookup.VoiceHotkey = voiceHotkey;
    lookup.Endpoint = lookupEndpoint;
    lookup.Model = string.IsNullOrWhiteSpace(LookupModelText.Text) ? LookupSettings.DefaultModel : LookupModelText.Text.Trim();
    lookup.QuickModel = string.IsNullOrWhiteSpace(LookupQuickModelText.Text) ? null : LookupQuickModelText.Text.Trim();
    lookup.SpeechModel = string.IsNullOrWhiteSpace(LookupSpeechModelText.Text)
      ? LookupSettings.DefaultSpeechModel
      : LookupSpeechModelText.Text.Trim();
    lookup.KeyProtected = lookupKey;
    lookup.FontFamily = LookupFontFamilyCombo.SelectedItem as string;
    lookup.FontSize = LookupFontSize.Value;
    lookup.Padding = LookupPadding.Value;
    lookup.MaxWidth = LookupWidth.Value;
    _settings.Settings.ClipboardHistoryMaxItems = (int)ClipboardHistorySlider.Value;
    _settings.Settings.DefaultFrom = (FromLangCombo.SelectedValue as string) ?? "auto";
    _settings.Settings.DefaultTo = (ToLangCombo.SelectedValue as string) ?? "zh-Hans";

    // Save proxy status tray settings
    _settings.Settings.ProxyStatus ??= new ProxyStatusSettings();
    _settings.Settings.ProxyStatus.Enabled = ProxyStatusEnabledCheck.IsChecked == true;
    _settings.Settings.ProxyStatus.RefreshIntervalSeconds = ProxyStatusSettings.NormalizeRefreshIntervalSeconds(
      ProxyStatusIntervalCombo.SelectedValue is int selectedSeconds
        ? selectedSeconds
        : ProxyStatusSettings.DefaultRefreshIntervalSeconds);
    _settings.Settings.ProxyStatus.RefreshOnNetworkChange = ProxyStatusNetworkChangeCheck.IsChecked == true;
    _settings.Settings.ProxyStatus.ExpectedCountries = ProxyStatusSettings.NormalizeExpectedCountries(ProxyStatusExpectedCountriesText.Text);
    ProxyStatusExpectedCountriesText.Text = _settings.Settings.ProxyStatus.ExpectedCountries;

    // Save UI language
    var oldLanguage = _settings.Settings.Language;
    _settings.Settings.Language = (LanguageCombo.SelectedValue as string) ?? "";

    // Save screenshot settings
    _settings.Settings.ScreenshotAutoCopy = ScreenshotAutoCopyCheck.IsChecked == true;
    _settings.Settings.ScreenshotAutoSave = ScreenshotAutoSaveCheck.IsChecked == true;
    _settings.Settings.ScreenshotSavePath = ScreenshotSavePathText.Text?.Trim() ?? "";
    _settings.Settings.ScreenshotFileNameFormat = string.IsNullOrWhiteSpace(ScreenshotFileNameFormatText.Text)
      ? "Screenshot_{0:yyyyMMdd_HHmmss}"
      : ScreenshotFileNameFormatText.Text.Trim();
    _settings.Settings.FloatingNotes ??= new FloatingNoteSettings();
    _settings.Settings.FloatingNotes.SaveDirectory = NoteSavePathText.Text?.Trim() ?? "";
    _settings.Settings.LongScreenshot ??= new LongScreenshotSettings();
    _settings.Settings.LongScreenshot.WheelNotchesPerStep = Math.Clamp((int)LongWheelNotchesSlider.Value, 1, 12);
    _settings.Settings.LongScreenshot.FrameIntervalMs = Math.Clamp((int)LongFrameIntervalSlider.Value, 100, 2000);
    _settings.Settings.LongScreenshot.MaxFrames = Math.Clamp((int)LongMaxFramesSlider.Value, 20, 500);
    _settings.Settings.LongScreenshot.MaxTotalHeightPx = Math.Clamp((int)LongMaxHeightSlider.Value, 5000, 200000);
    _settings.Settings.LongScreenshot.NoChangeDiffThresholdPercent = Math.Clamp(LongNoChangeThresholdSlider.Value, 0.1, 10.0);
    _settings.Settings.LongScreenshot.NoChangeConsecutiveCount = Math.Clamp((int)LongNoChangeCountSlider.Value, 2, 10);

    _updateClipboardHistoryMaxItems?.Invoke((int)ClipboardHistorySlider.Value);
    _applyProxyStatusSettings?.Invoke(_settings.Settings.ProxyStatus.Clone());

    // Handle auto start
    try
    {
      var exePath = Environment.ProcessPath;
      if (!string.IsNullOrWhiteSpace(exePath))
      {
        if (AutoStartCheck.IsChecked == true && !_autoStart.IsEnabled())
          _autoStart.Enable(exePath);
        else if (AutoStartCheck.IsChecked != true && _autoStart.IsEnabled())
          _autoStart.Disable();
      }
    }
    catch (Exception ex)
    {
      System.Windows.MessageBox.Show(
        string.Format(LocalizationService.GetString("Msg_AutoStartUpdateFailed", "Failed to update startup setting: {0}"), ex.Message),
        "transtools",
        MessageBoxButton.OK,
        MessageBoxImage.Warning);
    }

    // Save provider settings
    var providerId = (ProviderCombo.SelectedValue as string) ?? "mock";
    _settings.Settings.ActiveProviderId = providerId;

    if (!_settings.Settings.Providers.TryGetValue(providerId, out var ps))
    {
      ps = new ProviderSettings();
      _settings.Settings.Providers[providerId] = ps;
    }

    ps.Endpoint = string.IsNullOrWhiteSpace(EndpointText.Text) ? null : EndpointText.Text.Trim();
    ps.Region = string.IsNullOrWhiteSpace(RegionText.Text) ? null : RegionText.Text.Trim();

    if (string.Equals(providerId, "youdao", StringComparison.OrdinalIgnoreCase))
    {
      ps.AppId = string.IsNullOrWhiteSpace(YoudaoAppIdText.Text) ? null : YoudaoAppIdText.Text.Trim();
      ps.Domain = NormalizeYoudaoDomain(YoudaoDomainCombo.SelectedValue as string);

      var secretPlain = YoudaoShowSecretCheck.IsChecked == true ? YoudaoSecretText.Text : YoudaoSecretPassword.Password;
      secretPlain = secretPlain?.Trim() ?? string.Empty;
      if (_clearYoudaoSecretRequested)
      {
        ps.AppSecretProtected = null;
      }
      else if (!string.IsNullOrWhiteSpace(secretPlain))
      {
        ps.AppSecretProtected = SecretProtector.ProtectString(secretPlain);
      }
      else if (!string.IsNullOrWhiteSpace(_existingYoudaoSecretProtected))
      {
        ps.AppSecretProtected = _existingYoudaoSecretProtected;
      }

      ps.KeyProtected = null;
    }
    else
    {
      ps.AppId = null;
      ps.Domain = null;
      ps.AppSecretProtected = null;

      var keyPlain = ShowKeyCheck.IsChecked == true ? KeyText.Text : KeyPassword.Password;
      keyPlain = keyPlain?.Trim() ?? string.Empty;
      if (_clearKeyRequested)
      {
        ps.KeyProtected = null;
      }
      else if (!string.IsNullOrWhiteSpace(keyPlain))
      {
        ps.KeyProtected = SecretProtector.ProtectString(keyPlain);
      }
      else if (!string.IsNullOrWhiteSpace(_existingKeyProtected))
      {
        ps.KeyProtected = _existingKeyProtected;
      }
    }

    // Save bubble settings
    _settings.Settings.Bubble = bubbleAppearance;

    // Save paste history bubble settings
    _settings.Settings.PasteHistoryBubble = pasteHistoryAppearance;
    _settings.Settings.CustomBubbleSkins = _customBubbleSkins.Select(BubbleSkinService.CloneSkin).ToList();

    if (!forUpdate)
      _settings.Save();
    LoadLookupFields();

    // Apply language change if needed - restart app
    if (!forUpdate && oldLanguage != _settings.Settings.Language)
    {
      var result = System.Windows.MessageBox.Show(
        LocalizationService.GetString("Msg_RestartRequired"),
        "transtools",
        MessageBoxButton.YesNo,
        MessageBoxImage.Question);

      if (result == MessageBoxResult.Yes)
      {
        RestartApplication();
        return true;
      }
    }

    _clearKeyRequested = false;
    _clearYoudaoSecretRequested = false;
    _existingKeyProtected = ps.KeyProtected;
    _existingYoudaoSecretProtected = ps.AppSecretProtected;
    YoudaoSecretHint.Visibility = string.IsNullOrWhiteSpace(ps.AppSecretProtected) ? Visibility.Collapsed : Visibility.Visible;

    if (!forUpdate)
      System.Windows.MessageBox.Show(
        Services.LocalizationService.GetString("Msg_SettingsSaved"),
        "transtools",
        MessageBoxButton.OK,
        MessageBoxImage.Information);
    return true;
  }

  private static void RestartApplication()
  {
    var exePath = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(exePath))
    {
      var launch = new System.Diagnostics.ProcessStartInfo(exePath);
      foreach (var arg in Environment.GetCommandLineArgs().Skip(1))
        launch.ArgumentList.Add(arg);
      System.Diagnostics.Process.Start(launch)?.Dispose();
      System.Windows.Application.Current.Shutdown();
    }
  }

  private void SetKeyVisibility(bool visible)
  {
    if (visible)
    {
      KeyText.Text = KeyPassword.Password;
      KeyText.Visibility = Visibility.Visible;
      KeyPassword.Visibility = Visibility.Collapsed;
    }
    else
    {
      KeyPassword.Password = KeyText.Text;
      KeyPassword.Visibility = Visibility.Visible;
      KeyText.Visibility = Visibility.Collapsed;
    }
  }

  private void SetYoudaoSecretVisibility(bool visible)
  {
    if (visible)
    {
      YoudaoSecretText.Text = YoudaoSecretPassword.Password;
      YoudaoSecretText.Visibility = Visibility.Visible;
      YoudaoSecretPassword.Visibility = Visibility.Collapsed;
    }
    else
    {
      YoudaoSecretPassword.Password = YoudaoSecretText.Text;
      YoudaoSecretPassword.Visibility = Visibility.Visible;
      YoudaoSecretText.Visibility = Visibility.Collapsed;
    }
  }

  private void ApplyProviderVisibility(string providerId)
  {
    var isYoudao = string.Equals(providerId, "youdao", StringComparison.OrdinalIgnoreCase);

    KeyRow.Visibility = isYoudao ? Visibility.Collapsed : Visibility.Visible;
    YoudaoAppIdRow.Visibility = isYoudao ? Visibility.Visible : Visibility.Collapsed;
    YoudaoDomainRow.Visibility = isYoudao ? Visibility.Visible : Visibility.Collapsed;
    YoudaoSecretRow.Visibility = isYoudao ? Visibility.Visible : Visibility.Collapsed;
  }

  private void UpdateClipboardHistoryLabel()
  {
    ClipboardHistoryLabel.Text = $"{ClipboardHistorySlider.Value:F0}";
  }

  private void UpdateLookupBubbleLabels()
  {
    LookupFontSizeLabel.Text = $"{LookupFontSize.Value:F0} px";
    LookupPaddingLabel.Text = $"{LookupPadding.Value:F0} px";
    LookupWidthLabel.Text = $"{LookupWidth.Value:F0} px";
    UpdateLookupBubblePreview();
  }

  private void UpdateLookupBubblePreview()
  {
    if (LookupBubblePreview is null || LookupBubblePreviewText is null)
      return;

    try
    {
      var appearance = ReadBubbleAppearance(false);
      var textColor = (WpfColor)WpfColorConverter.ConvertFromString(appearance.TextColor);
      var borderColor = (WpfColor)WpfColorConverter.ConvertFromString(appearance.BorderColor);

      LookupBubblePreview.Background = BubbleSkinService.CreateBackground(appearance);
      LookupBubblePreview.BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor);
      LookupBubblePreview.CornerRadius = new CornerRadius(CornerRadiusSlider.Value);
      LookupBubblePreview.Padding = new Thickness(LookupPadding.Value);
      LookupBubblePreview.MaxWidth = Math.Clamp(LookupWidth.Value, 200, 460);

      LookupBubblePreviewText.Foreground = new System.Windows.Media.SolidColorBrush(textColor);
      LookupBubblePreviewText.FontSize = LookupFontSize.Value;
      var previewFont = (LookupFontFamilyCombo.SelectedItem as string) ?? (FontFamilyCombo.SelectedItem as string);
      if (!string.IsNullOrWhiteSpace(previewFont))
      {
        LookupBubblePreviewText.FontFamily = BubbleSkinService.CreateFontFamily(previewFont);
      }
    }
    catch
    {
      // Ignore invalid color values while typing.
    }
  }

  private void UpdateLongScreenshotLabels()
  {
    LongWheelNotchesLabel.Text = $"{LongWheelNotchesSlider.Value:F0}";
    LongFrameIntervalLabel.Text = $"{LongFrameIntervalSlider.Value:F0} ms";
    LongMaxFramesLabel.Text = $"{LongMaxFramesSlider.Value:F0}";
    LongMaxHeightLabel.Text = $"{LongMaxHeightSlider.Value:F0} px";
    LongNoChangeThresholdLabel.Text = $"{LongNoChangeThresholdSlider.Value:F1}%";
    LongNoChangeCountLabel.Text = $"{LongNoChangeCountSlider.Value:F0}";
  }

  private sealed record ProviderChoice(string Id, string Name);
  private sealed record DomainChoice(string Id, string Name);
  private sealed record LanguageChoice(string Id, string Name);
  private sealed record ProxyIntervalChoice(int Seconds, string Label);
}


