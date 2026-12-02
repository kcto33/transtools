using System.Globalization;
using System.Text.RegularExpressions;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

internal sealed record CurrencyAmount(string Code, decimal Amount);

internal static class LookupCurrency
{
  private static readonly Regex AmountPattern = new(
    @"^(?:(?<code>[A-Z]{3})\s*(?<amount>\d[\d., ]*)|(?<amount>\d[\d., ]*?)\s*(?<code>[A-Z]{3}))$",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
  private static readonly Regex DecimalPattern = new(
    @"^(?:\d+|\d{1,3}(?:,\d{3})+)(?:\.\d+)?$",
    RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
  private static readonly Dictionary<string, (string Chinese, string English, string Country)> Names = new(StringComparer.Ordinal)
  {
    ["ARS"] = ("阿根廷比索", "Argentine peso", "阿根廷"),
    ["AUD"] = ("澳元", "Australian dollar", "澳大利亚"),
    ["BOB"] = ("玻利维亚诺", "Bolivian boliviano", "玻利维亚"),
    ["BRL"] = ("巴西雷亚尔", "Brazilian real", "巴西"),
    ["CAD"] = ("加元", "Canadian dollar", "加拿大"),
    ["CHF"] = ("瑞士法郎", "Swiss franc", "瑞士"),
    ["CNY"] = ("人民币", "Chinese yuan", "中国"),
    ["EUR"] = ("欧元", "euro", "欧元区"),
    ["GBP"] = ("英镑", "British pound", "英国"),
    ["HKD"] = ("港币", "Hong Kong dollar", "中国香港"),
    ["IDR"] = ("印尼盾", "Indonesian rupiah", "印度尼西亚"),
    ["INR"] = ("印度卢比", "Indian rupee", "印度"),
    ["JPY"] = ("日元", "Japanese yen", "日本"),
    ["KRW"] = ("韩元", "South Korean won", "韩国"),
    ["MXN"] = ("墨西哥比索", "Mexican peso", "墨西哥"),
    ["NZD"] = ("新西兰元", "New Zealand dollar", "新西兰"),
    ["RUB"] = ("俄罗斯卢布", "Russian ruble", "俄罗斯"),
    ["SGD"] = ("新加坡元", "Singapore dollar", "新加坡"),
    ["THB"] = ("泰铢", "Thai baht", "泰国"),
    ["TRY"] = ("土耳其里拉", "Turkish lira", "土耳其"),
    ["TWD"] = ("新台币", "New Taiwan dollar", "中国台湾"),
    ["USD"] = ("美元", "US dollar", "美国"),
    ["VND"] = ("越南盾", "Vietnamese dong", "越南"),
    ["ZAR"] = ("南非兰特", "South African rand", "南非"),
  };
  private static readonly Dictionary<string, string> TargetAliases = CreateTargetAliases();
  private static readonly string CurrencyNames = string.Join("|", TargetAliases.Keys.OrderByDescending(x => x.Length).Select(Regex.Escape));
  private static readonly Regex TargetPattern = new(
    @"(?:换算(?:成|为|到)?|换成|兑换成|折(?:算|合|成)?|约?合|等于|多少|(?:默认)?(?:用|按)|默认|\b(?:in|into|to|how many)\s+)\s*(?:(?:大概|大约|约)?多少\s*)?(?<code>"
      + CurrencyNames + @")(?![A-Za-z])",
    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
  private static readonly Regex CurrencyMention = new(
    @"(?<![A-Za-z])(?:" + CurrencyNames + @")(?![A-Za-z])|(?<![A-Za-z])Bs\.?(?=\s*\d)|\p{Sc}|(?<=\d)\s*[块元圆镑欧刀円]",
    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

  internal static bool MayContainAmount(string text) => CurrencyMention.IsMatch(text);

  internal static CurrencyAmount? ParseSelectedAmount(string text)
  {
    var match = AmountPattern.Match(text.Trim().Replace('\u00A0', ' ').Replace('\u202F', ' '));
    var code = match.Groups["code"].Value;
    return match.Success && Names.ContainsKey(code)
      ? ParseAmount(code, match.Groups["amount"].Value.Trim())
      : null;
  }

  internal static CurrencyAmount? ParseAmount(string code, string text)
  {
    if (!IsCode(code) || !DecimalPattern.IsMatch(text) ||
        !decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var amount) ||
        amount > 1_000_000_000_000_000m)
      return null;

    return new CurrencyAmount(code, amount);
  }

  internal static bool IsCode(string? value)
  {
    return value is { Length: 3 } && value.All(c => c is >= 'A' and <= 'Z');
  }

  internal static string GetName(string code, bool chinese)
  {
    return Names.TryGetValue(code, out var name) ? (chinese ? name.Chinese : name.English) : code;
  }

  internal static string Describe(string code, bool chinese)
  {
    if (!Names.TryGetValue(code, out var name))
      return code;
    return chinese ? $"{code} 是{name.Country}的货币，称为{name.Chinese}。" : $"{code} is the {name.English}.";
  }

  internal static string? GetExplicitTarget(string question)
  {
    var targets = TargetPattern.Matches(question)
      .Select(m => TargetAliases[m.Groups["code"].Value]).Distinct().Take(2).ToArray();
    return targets.Length == 1 ? targets[0] : null;
  }

  internal static bool ObservePreference(LookupSettings settings, string currency)
  {
    if (currency == settings.PreferredCurrency)
    {
      if (settings.PendingCurrency is null)
        return false;
      settings.PendingCurrency = null;
      settings.PendingCurrencyCount = 0;
      return true;
    }

    var count = currency == settings.PendingCurrency ? settings.PendingCurrencyCount + 1 : 1;
    if (count >= 3)
    {
      settings.PreferredCurrency = currency;
      settings.PendingCurrency = null;
      settings.PendingCurrencyCount = 0;
    }
    else
    {
      settings.PendingCurrency = currency;
      settings.PendingCurrencyCount = count;
    }
    return true;
  }

  private static Dictionary<string, string> CreateTargetAliases()
  {
    var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (code, name) in Names)
    {
      aliases[code] = code;
      aliases[name.Chinese] = code;
      aliases[name.English] = code;
      aliases[name.English + "s"] = code;
    }

    aliases["美金"] = "USD";
    aliases["人民币元"] = "CNY";
    aliases["人民币"] = "CNY";
    aliases["yuan"] = "CNY";
    aliases["dollars"] = "USD";
    aliases["yen"] = "JPY";
    aliases["日圆"] = "JPY";
    aliases["港元"] = "HKD";
    aliases["台币"] = "TWD";
    return aliases;
  }
}
