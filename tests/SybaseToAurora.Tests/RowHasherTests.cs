using System.Globalization;
using SybaseToAurora.Function.Hashing;
using Xunit;

namespace SybaseToAurora.Tests;

public sealed class RowHasherTests
{
    private static readonly string[] Columns = ["trade_id", "symbol", "price", "trade_date", "counterparty"];

    private static object?[] SampleRow() =>
        [1, "AAPL", 189.12m, new DateTime(2026, 11, 27, 9, 30, 0, DateTimeKind.Unspecified), "ACME BANK"];

    private static byte[] HashOf(string[] columns, object?[] row)
    {
        using var hasher = new RowHasher(columns);
        return hasher.Hash(row);
    }

    [Fact]
    public void Hash_IsSha256Length() => Assert.Equal(32, HashOf(Columns, SampleRow()).Length);

    [Fact]
    public void Hash_IsDeterministic_AcrossInstancesAndCalls()
    {
        using var hasher = new RowHasher(Columns);
        var first = hasher.Hash(SampleRow());
        var second = hasher.Hash(SampleRow());
        Assert.Equal(first, second);
        Assert.Equal(first, HashOf(Columns, SampleRow()));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    [InlineData("tr-TR")]
    public void Hash_IsIndependentOfCurrentCulture(string culture)
    {
        var expected = HashOf(Columns, SampleRow());
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            Assert.Equal(expected, HashOf(Columns, SampleRow()));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void Hash_IsIndependentOfColumnOrder()
    {
        string[] reordered = ["counterparty", "trade_date", "price", "symbol", "trade_id"];
        var row = SampleRow();
        object?[] reorderedRow = [row[4], row[3], row[2], row[1], row[0]];
        Assert.Equal(HashOf(Columns, row), HashOf(reordered, reorderedRow));
    }

    [Fact]
    public void Hash_IgnoresColumnNameCase() =>
        Assert.Equal(HashOf(Columns, SampleRow()), HashOf(Columns.Select(c => c.ToUpperInvariant()).ToArray(), SampleRow()));

    [Fact]
    public void Hash_TreatsDecimalScaleAsEqual()
    {
        var a = SampleRow();
        var b = SampleRow();
        a[2] = 189.12m;
        b[2] = 189.1200m;
        Assert.Equal(HashOf(Columns, a), HashOf(Columns, b));
    }

    [Fact]
    public void Hash_DistinguishesNullFromEmptyString()
    {
        var a = SampleRow();
        var b = SampleRow();
        a[4] = null;
        b[4] = string.Empty;
        Assert.NotEqual(HashOf(Columns, a), HashOf(Columns, b));
    }

    [Fact]
    public void Hash_TreatsDbNullAsNull()
    {
        var a = SampleRow();
        var b = SampleRow();
        a[4] = null;
        b[4] = DBNull.Value;
        Assert.Equal(HashOf(Columns, a), HashOf(Columns, b));
    }

    [Fact]
    public void Hash_ResistsBoundaryShiftCollisions()
    {
        string[] cols = ["a", "b"];
        Assert.NotEqual(HashOf(cols, ["ab", "c"]), HashOf(cols, ["a", "bc"]));
    }

    [Fact]
    public void Hash_DistinguishesNumberFromString()
    {
        string[] cols = ["a"];
        Assert.NotEqual(HashOf(cols, [1]), HashOf(cols, ["1"]));
    }

    [Fact]
    public void Hash_TreatsIntegralWidthsAsEqual()
    {
        string[] cols = ["a"];
        Assert.Equal(HashOf(cols, [(short)7]), HashOf(cols, [7L]));
    }

    [Fact]
    public void Hash_ChangesWhenAnyValueChanges()
    {
        var baseline = HashOf(Columns, SampleRow());
        for (var i = 0; i < Columns.Length; i++)
        {
            var row = SampleRow();
            row[i] = i switch
            {
                0 => 2,
                1 => "MSFT",
                2 => 189.13m,
                3 => new DateTime(2026, 11, 27, 9, 30, 1, DateTimeKind.Unspecified),
                _ => "OTHER",
            };
            Assert.NotEqual(baseline, HashOf(Columns, row));
        }
    }

    [Fact]
    public void Hash_NormalisesLocalDateTimeToUtc()
    {
        var utc = new DateTime(2026, 11, 27, 9, 30, 0, DateTimeKind.Utc);
        string[] cols = ["t"];
        Assert.Equal(HashOf(cols, [utc]), HashOf(cols, [utc.ToLocalTime()]));
        Assert.Equal(HashOf(cols, [utc]), HashOf(cols, [new DateTimeOffset(utc).ToOffset(TimeSpan.FromHours(5))]));
    }

    [Fact]
    public void Hash_HandlesLargeStrings()
    {
        string[] cols = ["s"];
        var big = new string('x', 100_000);
        Assert.NotEqual(HashOf(cols, [big]), HashOf(cols, [big + "y"]));
    }

    [Fact]
    public void Hash_IsStableAcrossReleases()
    {
        // Golden value: if this fails, the canonical form changed and existing rows will no longer dedup.
        // Bump RowHasher.AlgorithmVersion and follow docs/adr/0001-row-hash-dedup.md instead of editing this.
        var hex = Convert.ToHexStringLower(HashOf(Columns, SampleRow()));
        Assert.True(GoldenHash == hex, $"Golden hash changed. Actual: {hex}");
    }

    // Recorded from algorithm version 1.
    internal const string GoldenHash = "0695d3a832a22114c2455edd7e632c86695c56b4f235c940ec1d9172a2b43fd0";

    [Fact]
    public void Ctor_RejectsDuplicateColumns() =>
        Assert.Throws<ArgumentException>(() => new RowHasher(["a", "A"]));

    [Fact]
    public void Hash_RejectsWrongArity()
    {
        using var hasher = new RowHasher(Columns);
        Assert.Throws<ArgumentException>(() => hasher.Hash(new object?[] { 1 }));
    }

    [Theory]
    [InlineData("1.5000", "1.5")]
    [InlineData("100", "100")]
    [InlineData("100.000", "100")]
    [InlineData("-0.000", "0")]
    [InlineData("0.010", "0.01")]
    public void NormaliseDecimal(string input, string expected) =>
        Assert.Equal(expected, RowHasher.NormaliseDecimal(decimal.Parse(input, CultureInfo.InvariantCulture)));
}
