using DeltaCrafter.Core.L0;
using Xunit;

namespace DeltaCrafter.Core.Tests;

public class TextMatchTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" .，· ")]
    public void Empty_normalized_target_cannot_confirm_a_recipe(string target) =>
        Assert.False(TextMatch.LineContains("其他物品", target));

    [Theory]
    [InlineData("7.62×39mm AP", "7毛2x39mmAP")]
    [InlineData("7.62×51mm BPZ", "7`62×51mmBPZ")]
    [InlineData("OE2战斗兴奋剂", "0E2战斗兴奋剂")]
    public void Canonical_folds_observed_ocr_variants(string expected, string observed)
    {
        Assert.Equal(TextMatch.Canonical(expected), TextMatch.Canonical(observed));
    }

    [Fact]
    public void Catalog_lookup_matches_ocr_aliases_and_rejects_ambiguous_neighbours()
    {
        CatalogItem[] items =
        [
            new() { Name = "感知激活针", Ocr = "感知氵敫活针" },
            new() { Name = "7.62×39mm AP" },
            new() { Name = "7.62×39mm PS" },
        ];
        Assert.Equal("感知激活针", CatalogNameResolver.Resolve(items, "感知氵敫活针"));
        Assert.Equal("感知激活针", CatalogNameResolver.Resolve(items, "感知激活计"));
        Assert.Equal("7.62×39mm PS", CatalogNameResolver.Resolve(items, "7毛2x39mmPS"));
        Assert.Null(CatalogNameResolver.Resolve(items, "7.62×39mm AS"));
        Assert.Null(CatalogNameResolver.Resolve(items, "AP"));
    }

    [Fact]
    public void Substring_distance_ignores_price_and_badge_text()
    {
        int distance = TextMatch.SubstringDistance("1250 7.62×39mm AP 已解锁", "7.62×39mm AP");

        Assert.Equal(0, distance);
    }

    [Fact]
    public void Similar_ammunition_variants_remain_distinguishable()
    {
        int distance = TextMatch.SubstringDistance("7.62×39mm BP", "7.62×39mm AP");

        Assert.Equal(1, distance);
    }
}
