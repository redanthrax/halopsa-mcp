using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using ModelContextProtocol.Protocol;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>How long a tool call may run and how much text its result may hold.</summary>
internal sealed class McpToolLimits {
    internal const string CallTimeoutEnv = "MCP_TOOL_TIMEOUT_SECONDS";
    internal const int DefaultCallTimeoutSeconds = 200;
    internal const int MaxCallTimeoutSeconds = 230;
    internal const int HaloPsaRequestTimeoutSeconds = 60;
    internal const int MaxResultChars = ApiOutputLimiter.MaxChars;

    internal static readonly McpToolLimits Default = new();

    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(DefaultCallTimeoutSeconds);

    public static McpToolLimits FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[CallTimeoutEnv];
        if (string.IsNullOrWhiteSpace(raw)) {
            return Default;
        }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            || seconds < 1 || seconds > MaxCallTimeoutSeconds) {
            throw new InvalidOperationException($"{CallTimeoutEnv} must be an integer from 1 to {MaxCallTimeoutSeconds}.");
        }
        return new McpToolLimits { CallTimeout = TimeSpan.FromSeconds(seconds) };
    }

    internal string CallTimeoutMessage() =>
        string.Create(CultureInfo.InvariantCulture,
            $"HaloPSA didn't answer within {(int)CallTimeout.TotalSeconds} s, so the call was stopped. Try a narrower request or a smaller page.");

    internal static string RequestTimeoutMessage() =>
        string.Create(CultureInfo.InvariantCulture,
            $"HaloPSA didn't answer within {HaloPsaRequestTimeoutSeconds} s. Try again, or a narrower request or a smaller page.");

    /// <summary>Keeps the text blocks of a result within <see cref="MaxResultChars"/> together.</summary>
    internal static void LimitText(CallToolResult result, int maxChars = MaxResultChars) {
        var blocks = result.Content.OfType<TextContentBlock>().ToList();
        var total = blocks.Sum(b => b.Text?.Length ?? 0);
        if (total <= maxChars) {
            return;
        }
        var largest = blocks.MaxBy(b => b.Text?.Length ?? 0)!;
        var others = total - (largest.Text?.Length ?? 0);
        largest.Text = ApiOutputLimiter.LimitText(largest.Text ?? "", Math.Max(0, maxChars - others));
        var used = largest.Text.Length;
        foreach (var block in blocks.Where(b => b != largest)) {
            block.Text = ApiOutputLimiter.LimitText(block.Text ?? "", Math.Max(0, maxChars - used));
            used += block.Text.Length;
        }
    }
}
