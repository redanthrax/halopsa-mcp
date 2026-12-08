using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class OrgTimeZoneTests {
    private static readonly DateTimeOffset Winter = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Summer = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, 0, 0)]
    [InlineData("Not/AZone", 0, 0)]
    [InlineData("America/Los_Angeles", 480, 420)]
    [InlineData("Europe/Berlin", -60, -120)]
    public void Offsets_follow_the_configured_zone_and_daylight_time(string? zone, int winter, int summer) {
        WithZone(zone, () => {
            Assert.Equal(winter, OrgTimeZone.UtcOffsetMinutes(Winter));
            Assert.Equal(summer, OrgTimeZone.UtcOffsetMinutes(Summer));
        });
    }

    [Fact]
    public void Session_instructions_name_the_zone_only_when_configured() {
        var config = new AppConfig { AuthBaseUrl = "http://localhost", HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example" } };

        WithZone(null, () =>
            Assert.DoesNotContain("time zone", McpSessionInstructions.Build(config, authenticated: true, McpHostMode.Http), StringComparison.Ordinal));
        WithZone("America/Los_Angeles", () =>
            Assert.Contains("America/Los_Angeles", McpSessionInstructions.Build(config, authenticated: true, McpHostMode.Http), StringComparison.Ordinal));
    }

    private static void WithZone(string? zone, Action body) {
        Environment.SetEnvironmentVariable(OrgTimeZone.EnvName, zone);
        try {
            body();
        } finally {
            Environment.SetEnvironmentVariable(OrgTimeZone.EnvName, null);
        }
    }
}
