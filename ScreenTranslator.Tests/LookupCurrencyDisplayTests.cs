using System.Globalization;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupCurrencyDisplayTests
{
  [Theory]
  [InlineData("100 sek", "SEK", "100")]
  [InlineData("DKK 100", "DKK", "100")]
  [InlineData("EUR 1.250,50", "EUR", "1250.50")]
  [InlineData("1,250.50 EUR", "EUR", "1250.50")]
  [InlineData("IDR 1.250.500", "IDR", "1250500")]
  [InlineData("NOK 1\u202f250,50", "NOK", "1250.50")]
  public void ParsesClearPricesIndependentlyOfTheDisplayNameTable(string selection, string code, string expected)
  {
    Assert.True(LookupCurrency.MayContainAmount(selection));
    Assert.Equal(new CurrencyAmount(code, decimal.Parse(expected, CultureInfo.InvariantCulture)),
      LookupCurrency.ParseSelectedAmount(selection));
  }

  [Theory]
  [InlineData("IDR 25.000")]
  [InlineData("EUR 1,250")]
  [InlineData("EUR 1,234.567,89")]
  public void AmbiguousDisplaySeparatorsDeferToTheModel(string selection)
  {
    Assert.True(LookupCurrency.MayContainAmount(selection));
    Assert.Null(LookupCurrency.ParseSelectedAmount(selection));
  }

  [Fact]
  public void ALocalizedPhraseWithAnIsoCodeKeepsTheModelConversionEnabled()
  {
    Assert.True(LookupCurrency.MayContainAmount("Dagens lunch – 120 SEK"));
    Assert.Equal("DKK", LookupCurrency.GetExplicitTarget("折合 DKK"));
    Assert.Null(LookupCurrency.GetExplicitTarget("to add"));
    Assert.False(LookupCurrency.MayContainAmount("Apollo 11"));
    Assert.False(LookupCurrency.MayContainAmount("ABC 120"));
  }

  [Theory]
  [InlineData("炸猪排咖喱饭售价880日元，约合4美元左右。", "炸猪排咖喱饭售价880日元。")]
  [InlineData("Katsu curry (about $4).", "Katsu curry.")]
  [InlineData("炒饭售价两万五千印尼盾（约合人民币11元）", "炒饭售价两万五千印尼盾")]
  [InlineData("周二水位约为83%。", "周二水位约为83%。")]
  [InlineData("公交车票价约为100日元。", "公交车票价约为100日元。")]
  public void RemovesModelConversionsButPreservesOriginalPrices(string answer, string expected)
  {
    Assert.Equal(expected, LookupCurrency.RemoveEstimatedConversion(answer, "USD"));
  }
}
