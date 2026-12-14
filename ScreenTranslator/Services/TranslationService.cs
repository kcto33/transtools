using ScreenTranslator.Models;
using ScreenTranslator.Translation;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenTranslator.Services;

public sealed class TranslationService
{
  private const int MaxBatchChars = 1500;
  private readonly SettingsService _settings;
  private readonly Func<ITranslationProvider>? _providerFactory;
  private readonly TranslationResultCache _cache = new();
  private static readonly Regex CompoundWordPattern = new(
    @"(?<=[a-z])(?=[A-Z])|[_\-]+|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])",
    RegexOptions.Compiled);
  private static readonly Regex LineBreakPattern = new(@"(\r\n|\r|\n)", RegexOptions.Compiled);
  private static readonly Regex CommandStartPattern = new(
    @"^\s*(dotnet|npm|npx|yarn|pnpm|git|cargo|python|pip|node|go|java|javac|msbuild|pwsh|powershell|cmd)\b",
    RegexOptions.Compiled | RegexOptions.IgnoreCase);
  private static readonly Regex PathLikePattern = new(
    @"^(?:[A-Za-z]:[\\/]|\.{1,2}[\\/]|[\\/]|[^\s]+[\\/][^\s]+)$",
    RegexOptions.Compiled);
  private static readonly Regex CommandLineOptionPattern = new(
    @"(^|\s)--[A-Za-z0-9][A-Za-z0-9_-]*(?=\s|=|$)",
    RegexOptions.Compiled);
  private static readonly Regex InlineTechnicalTermPattern = new(
    @"\bI/O\b",
    RegexOptions.Compiled | RegexOptions.IgnoreCase);

  public TranslationService(SettingsService settings)
  {
    _settings = settings;
  }

  internal TranslationService(SettingsService settings, Func<ITranslationProvider> providerFactory)
  {
    _settings = settings;
    _providerFactory = providerFactory;
  }

  public ITranslationProvider CreateProvider()
  {
    if (_providerFactory is not null)
      return _providerFactory();

    if (_settings.SharedAccess.IsEnabled)
    {
      if (!_settings.SharedAccess.HasTranslation)
        throw new SharedAccessException("Access_ActivationRequired");
      return CreateYoudao(_settings.Settings.SharedAccess.Youdao);
    }

    var id = _settings.Settings.ActiveProviderId?.Trim().ToLowerInvariant();

    return id switch
    {
      "youdao" => CreateYoudao(),
      "deepl" => CreateDeepL(),
      "google" => CreateGoogle(),
      "mock" or null or "" => new MockTranslationProvider(),
      _ => new MockTranslationProvider(),
    };
  }

  public async Task<string> TranslateAsync(string text, string from, string to, CancellationToken ct)
  {
    ct.ThrowIfCancellationRequested();
    if (string.IsNullOrWhiteSpace(text))
      return string.Empty;

    if (_settings.SharedAccess.IsEnabled && !_settings.SharedAccess.HasTranslation)
      await _settings.SharedAccess.RefreshConfigurationAsync(ct);

    var provider = CreateProvider();
    var normalizedText = text.Trim();
    var cacheable = ShouldCacheProvider(provider.Id);
    if (cacheable && _cache.TryGet(provider.Id, from, to, normalizedText, out var cachedTranslation))
      return cachedTranslation;

    string result;
    if (!LineBreakPattern.IsMatch(normalizedText))
    {
      result = await TranslateSingleSegmentAsync(provider, normalizedText, from, to, ct);
    }
    else
    {
      result = await TranslateMultiLineAsync(provider, normalizedText, from, to, ct);
    }

    if (cacheable && !string.IsNullOrWhiteSpace(result))
      _cache.Set(provider.Id, from, to, normalizedText, result);

    return result;
  }

  internal void ClearCache() => _cache.Clear();

  internal int CacheCount => _cache.Count;

  private static bool ShouldCacheProvider(string? providerId) =>
    !string.IsNullOrWhiteSpace(providerId) &&
    !string.Equals(providerId.Trim(), "mock", StringComparison.OrdinalIgnoreCase);

  private static async Task<string> TranslateMultiLineAsync(
    ITranslationProvider provider,
    string normalizedText,
    string from,
    string to,
    CancellationToken ct)
  {

    var parts = LineBreakPattern.Split(normalizedText);
    var builder = new StringBuilder(normalizedText.Length);
    var pendingProse = new StringBuilder();
    var pendingSingleBreak = string.Empty;

    async Task FlushPendingProseAsync()
    {
      if (pendingProse.Length > 0)
      {
        builder.Append(await TranslateSingleSegmentAsync(provider, pendingProse.ToString(), from, to, ct));
        pendingProse.Clear();
      }

      if (pendingSingleBreak.Length > 0)
      {
        builder.Append(pendingSingleBreak);
        pendingSingleBreak = string.Empty;
      }
    }

    var consecutiveLineBreaks = 0;
    foreach (var part in parts)
    {
      if (string.IsNullOrEmpty(part))
        continue;

      if (IsLineBreakToken(part))
      {
        consecutiveLineBreaks++;
        if (pendingProse.Length > 0 && consecutiveLineBreaks == 1)
        {
          pendingSingleBreak = part;
        }
        else
        {
          await FlushPendingProseAsync();
          builder.Append(part);
        }
        continue;
      }

      if (string.IsNullOrWhiteSpace(part))
      {
        await FlushPendingProseAsync();
        builder.Append(part);
        consecutiveLineBreaks = 0;
        continue;
      }

      consecutiveLineBreaks = 0;

      if (ShouldPreserveOriginalSegment(part))
      {
        await FlushPendingProseAsync();
        builder.Append(part);
        continue;
      }

      if (pendingProse.Length > 0 &&
          pendingProse.Length + pendingSingleBreak.Length + part.Length > MaxBatchChars)
      {
        await FlushPendingProseAsync();
      }

      if (pendingProse.Length > 0 && pendingSingleBreak.Length > 0)
      {
        pendingProse.Append(pendingSingleBreak);
        pendingSingleBreak = string.Empty;
      }

      pendingProse.Append(part);
    }

    await FlushPendingProseAsync();
    return builder.ToString();
  }

  internal static bool ShouldRetryWithSplitWords(string text, string translated)
  {
    if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(translated))
      return false;

    var normalizedText = text.Trim();
    var normalizedTranslated = translated.Trim();
    if (!string.Equals(normalizedText, normalizedTranslated, StringComparison.OrdinalIgnoreCase))
      return false;

    return HasCompoundWordBoundary(normalizedText);
  }

  internal static string SplitCompoundWords(string text)
  {
    if (string.IsNullOrWhiteSpace(text))
      return string.Empty;

    var normalized = CompoundWordPattern.Replace(text.Trim(), " ");
    return string.Join(" ", normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries));
  }

  private static bool HasCompoundWordBoundary(string text)
  {
    return CompoundWordPattern.IsMatch(text) && text.Any(char.IsLetter);
  }

  internal static bool ShouldPreserveOriginalSegment(string text)
  {
    if (string.IsNullOrWhiteSpace(text))
      return false;

    var trimmed = text.Trim();
    if (CommandStartPattern.IsMatch(trimmed))
      return true;

    if (PathLikePattern.IsMatch(trimmed)
      || CommandLineOptionPattern.IsMatch(trimmed)
      || trimmed.Contains(".csproj", StringComparison.OrdinalIgnoreCase)
      || trimmed.Contains(".sln", StringComparison.OrdinalIgnoreCase)
      || trimmed.Contains(".dll", StringComparison.OrdinalIgnoreCase)
      || trimmed.Contains(".exe", StringComparison.OrdinalIgnoreCase)
      || trimmed.Contains(".json", StringComparison.OrdinalIgnoreCase))
    {
      return true;
    }

    return false;
  }

  private static bool IsLineBreakToken(string text) =>
    string.Equals(text, "\r\n", StringComparison.Ordinal)
    || string.Equals(text, "\r", StringComparison.Ordinal)
    || string.Equals(text, "\n", StringComparison.Ordinal);

  private static async Task<string> TranslateSingleSegmentAsync(
    ITranslationProvider provider,
    string text,
    string from,
    string to,
    CancellationToken ct)
  {
    if (ShouldPreserveOriginalSegment(text))
      return text;

    var protectedText = ProtectInlineTechnicalTerms(text, out var protectedTerms);

    string translated;
    try
    {
      translated = await provider.TranslateAsync(protectedText, from, to, ct);
    }
    catch when (ShouldPreserveOriginalSegment(text))
    {
      return text;
    }

    translated = RestoreInlineTechnicalTerms(translated, protectedTerms);

    if (!ShouldRetryWithSplitWords(text, translated))
      return translated;

    var splitText = SplitCompoundWords(text);
    if (string.Equals(splitText, text, StringComparison.Ordinal))
      return translated;

    var protectedSplitText = ProtectInlineTechnicalTerms(splitText, out var splitProtectedTerms);
    var retried = await provider.TranslateAsync(protectedSplitText, from, to, ct);
    retried = RestoreInlineTechnicalTerms(retried, splitProtectedTerms);
    return string.IsNullOrWhiteSpace(retried) ? translated : retried;
  }

  private static string ProtectInlineTechnicalTerms(string text, out Dictionary<string, string> protectedTerms)
  {
    var terms = new Dictionary<string, string>(StringComparer.Ordinal);
    if (string.IsNullOrWhiteSpace(text))
    {
      protectedTerms = terms;
      return text;
    }

    var protectedText = InlineTechnicalTermPattern.Replace(text, match =>
    {
      var placeholder = $"TRNSTOOLSKEEP{terms.Count}TOKEN";
      terms[placeholder] = match.Value;
      return placeholder;
    });
    protectedTerms = terms;
    return protectedText;
  }

  private static string RestoreInlineTechnicalTerms(string text, Dictionary<string, string> protectedTerms)
  {
    if (string.IsNullOrEmpty(text) || protectedTerms.Count == 0)
      return text;

    foreach (var pair in protectedTerms)
      text = text.Replace(pair.Key, pair.Value, StringComparison.Ordinal);

    return text;
  }

  private ITranslationProvider CreateYoudao(ProviderSettings? sharedSettings = null)
  {
    var ps = sharedSettings;
    if (ps is null)
      _settings.Settings.Providers.TryGetValue("youdao", out ps);
    ps ??= new ProviderSettings();

    var endpoint = ps.Endpoint;
    var appId = ps.AppId ?? string.Empty;
    var domain = ps.Domain;
    var rejectFallback = ps.RejectFallback;
    var secret = string.Empty;
    if (!string.IsNullOrWhiteSpace(ps.AppSecretProtected))
    {
      try { secret = SecretProtector.UnprotectString(ps.AppSecretProtected); }
      catch { secret = string.Empty; }
    }

    return new YoudaoTranslationProvider(
      endpoint ?? "https://openapi.youdao.com/api",
      appId,
      secret,
      domain,
      rejectFallback);
  }

  private ITranslationProvider CreateDeepL()
  {
    _settings.Settings.Providers.TryGetValue("deepl", out var ps);
    ps ??= new ProviderSettings();

    var endpoint = ps.Endpoint;
    var apiKey = string.Empty;
    if (!string.IsNullOrWhiteSpace(ps.KeyProtected))
    {
      try { apiKey = SecretProtector.UnprotectString(ps.KeyProtected); }
      catch { apiKey = string.Empty; }
    }

    return new DeepLTranslationProvider(endpoint, apiKey);
  }

  private ITranslationProvider CreateGoogle()
  {
    _settings.Settings.Providers.TryGetValue("google", out var ps);
    ps ??= new ProviderSettings();

    var endpoint = ps.Endpoint;
    var apiKey = string.Empty;
    if (!string.IsNullOrWhiteSpace(ps.KeyProtected))
    {
      try { apiKey = SecretProtector.UnprotectString(ps.KeyProtected); }
      catch { apiKey = string.Empty; }
    }

    return new GoogleTranslationProvider(endpoint, apiKey);
  }
}
