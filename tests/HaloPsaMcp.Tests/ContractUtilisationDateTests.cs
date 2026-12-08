using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ContractUtilisationDateTests {
    private static readonly DateTime Fallback = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-11-01", 2026, 11, 1, 0)]
    [InlineData("2026-11-01T05:00:00Z", 2026, 11, 1, 5)]
    [InlineData("2026-11-01T05:00:00+02:00", 2026, 11, 1, 3)]
    public void Parses_iso_dates_as_utc(string input, int y, int m, int d, int h) {
        Assert.True(HaloPsaMcpTools.TryParseUtc(input, Fallback, out var utc));
        Assert.Equal(new DateTime(y, m, d, h, 0, 0, DateTimeKind.Utc), utc);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Empty_uses_fallback(string? input) {
        Assert.True(HaloPsaMcpTools.TryParseUtc(input, Fallback, out var utc));
        Assert.Equal(Fallback, utc);
    }

    [Theory]
    [InlineData("2026-11-01' OR 1=1 OR '")]
    [InlineData("next tuesday")]
    public void Rejects_non_dates(string input) =>
        Assert.False(HaloPsaMcpTools.TryParseUtc(input, Fallback, out _));
}
