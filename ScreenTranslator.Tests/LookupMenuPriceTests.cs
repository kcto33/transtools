using System.Drawing;
using ScreenTranslator.Services;
using Xunit;

namespace ScreenTranslator.Tests;

public sealed class LookupMenuPriceTests
{
  [Theory]
  [InlineData("IDR 25.000")]
  [InlineData("€1.234")]
  [InlineData("EUR 12,34.50")]
  [InlineData("€1 23,50")]
  [InlineData("EUR ¥120")]
  [InlineData("-€12.50")]
  [InlineData("− 12.50 EUR")]
  public void LocalMenuPriceDefersAmbiguousOrConflictingPrices(string token)
  {
    var candidate = LookupMenuPrice.FindFeaturedPrice([
      ("Nasi goreng", new RectangleF(20, 40, 160, 35)),
      (token, new RectangleF(230, 40, 140, 35)),
      ("Lemonade", new RectangleF(20, 120, 110, 20)),
      ("EUR 5", new RectangleF(230, 120, 70, 20)),
    ]);

    Assert.Null(candidate);
  }

  [Theory]
  [InlineData("BOB 130", "BOB", 130)]
  [InlineData("JPY 880", "JPY", 880)]
  [InlineData("IDR 25.000,50", "IDR", 25000.50)]
  [InlineData("IDR 25.000.000", "IDR", 25000000)]
  [InlineData("1,234.50 EUR", "EUR", 1234.50)]
  [InlineData("€1.234,50", "EUR", 1234.50)]
  [InlineData("€1\u202F234,50", "EUR", 1234.50)]
  [InlineData("GBP £18.50", "GBP", 18.50)]
  [InlineData("₩12000 KRW", "KRW", 12000)]
  public void LocalMenuPriceReadsAnExplicitCurrencyAndValidatedDisplayedNumber(string token, string code, double number)
  {
    var candidate = LookupMenuPrice.FindFeaturedPrice([
      ("Main course", new RectangleF(20, 40, 160, 35)),
      (token, new RectangleF(230, 40, 140, 35)),
    ]);

    Assert.NotNull(candidate);
    Assert.Equal("Main course", candidate.Label);
    Assert.Equal(new CurrencyAmount(code, (decimal)number), candidate.Amount);
  }

  [Fact]
  public void LocalMenuPriceMatchesNamesWithoutMatchingSubstringsOrAnotherVisibleItem()
  {
    var salad = LookupMenuPrice.FindFeaturedPrice([
      ("Ensalada €7", new RectangleF(20, 40, 260, 42)),
      ("Ensalada   de pollo €12", new RectangleF(20, 140, 260, 28)),
    ]);
    var water = new LookupMenuPrice("Water", new CurrencyAmount("EUR", 3));
    var soup = new LookupMenuPrice("Sopa de maní", new CurrencyAmount("BOB", 35));

    Assert.NotNull(salad);
    Assert.True(salad.IsNamedIn("Ensalada是一份沙拉。"));
    Assert.False(salad.IsNamedIn("Ensalada de pollo 是鸡肉沙拉。"));
    Assert.False(water.IsNamedIn("Watermelon juice 是西瓜汁。"));
    Assert.True(soup.IsNamedIn("Sopa de mani: peanut soup"));
  }

  [Fact]
  public void LocalMenuPriceDefersWhenTheSameNameHasMultiplePrices()
  {
    var candidate = LookupMenuPrice.FindFeaturedPrice([
      ("Ensalada €7", new RectangleF(20, 40, 260, 42)),
      ("Ensalada €12", new RectangleF(20, 140, 260, 28)),
    ]);

    Assert.Null(candidate);
  }

  [Fact]
  public void LocalMenuPriceDefersWhenThePriceCouldBelongToMoreThanOneAlignedLabel()
  {
    var candidate = LookupMenuPrice.FindFeaturedPrice([
      ("Nasi goreng", new RectangleF(20, 40, 110, 32)),
      ("Chicken satay", new RectangleF(165, 40, 120, 32)),
      ("IDR 25000", new RectangleF(340, 40, 120, 32)),
    ]);

    Assert.Null(candidate);
  }
}
