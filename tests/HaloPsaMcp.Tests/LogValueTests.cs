using HaloPsaMcp.Modules.Common.Security;
using Xunit;

namespace HaloPsaMcp.Tests;

public class LogValueTests {
    [Theory]
    [InlineData("/mcp", "/mcp")]
    [InlineData("/mcp\r\nfake log line", "/mcpfake log line")]
    [InlineData(null, "")]
    public void Strips_line_breaks(string? input, string expected) =>
        Assert.Equal(expected, LogValue.Clean(input));
}
