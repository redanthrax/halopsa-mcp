using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Opt-in OAuth 2.1 <c>client_credentials</c> grant configuration for headless external skill runners.
/// When enabled, external callers authenticate to <c>/token</c> with a dedicated MCP service client ID
/// and secret and receive a short-lived opaque <c>mcp_...</c> session token backed by a HaloPSA
/// API-only client-credentials token that remains server-side.
/// </summary>
internal sealed record ClientCredentialsOptions {
    internal const string EnabledEnv = "MCP_CLIENT_CREDENTIALS_ENABLED";
    internal const string ServiceClientIdEnv = "MCP_SERVICE_CLIENT_ID";
    internal const string ServiceClientSecretEnv = "MCP_SERVICE_CLIENT_SECRET";
    internal const string HaloClientIdEnv = "HALOPSA_SERVICE_CLIENT_ID";
    internal const string HaloClientSecretEnv = "HALOPSA_SERVICE_CLIENT_SECRET";
    internal const string HaloScopesEnv = "HALOPSA_SERVICE_SCOPES";

    internal const string DefaultHaloScopes = "read:tickets edit:tickets read:customers read:assets read:knowledge";

    internal static readonly ClientCredentialsOptions Disabled = new();

    public bool Enabled { get; init; }
    public string ServiceClientId { get; init; } = "";
    public string ServiceClientSecret { get; init; } = "";
    public string HaloClientId { get; init; } = "";
    public string HaloClientSecret { get; init; } = "";
    public string HaloScopes { get; init; } = DefaultHaloScopes;

    internal static bool IsConfigured =>
        McpRuntime.HostMode == McpHostMode.Http && IsEnabledFlag(Environment.GetEnvironmentVariable(EnabledEnv));

    internal static ClientCredentialsOptions FromConfiguration(IConfiguration configuration, McpHostMode? hostMode = null) {
        ArgumentNullException.ThrowIfNull(configuration);
        var mode = hostMode ?? McpRuntime.HostMode;
        if (mode != McpHostMode.Http || !IsEnabledFlag(configuration[EnabledEnv])) {
            return Disabled;
        }

        var problems = new List<string>();
        var serviceClientId = ReadValue(configuration[ServiceClientIdEnv]);
        if (string.IsNullOrEmpty(serviceClientId)) {
            problems.Add($"{ServiceClientIdEnv} is required");
        }

        var serviceClientSecret = ReadSecret(configuration, ServiceClientSecretEnv);
        if (string.IsNullOrEmpty(serviceClientSecret)) {
            problems.Add($"{ServiceClientSecretEnv} (or {ServiceClientSecretEnv}_FILE) is required");
        }

        var haloClientId = ReadValue(configuration[HaloClientIdEnv]) ?? ReadValue(configuration[WorkflowOptions.ClientIdEnv]);
        if (string.IsNullOrEmpty(haloClientId)) {
            problems.Add($"{HaloClientIdEnv} (or {WorkflowOptions.ClientIdEnv}) is required");
        }

        var haloClientSecret = ReadSecret(configuration, HaloClientSecretEnv) ?? ReadSecret(configuration, WorkflowOptions.ClientSecretEnv);
        if (string.IsNullOrEmpty(haloClientSecret)) {
            problems.Add($"{HaloClientSecretEnv} (or {WorkflowOptions.ClientSecretEnv}) is required");
        }

        var scopes = ReadValue(configuration[HaloScopesEnv]) ?? DefaultHaloScopes;

        if (problems.Count > 0) {
            throw new InvalidOperationException(
                $"OAuth client_credentials grant is on ({EnabledEnv}=true) but its configuration is invalid:\n- " +
                string.Join("\n- ", problems));
        }

        return new ClientCredentialsOptions {
            Enabled = true,
            ServiceClientId = serviceClientId!,
            ServiceClientSecret = serviceClientSecret!,
            HaloClientId = haloClientId!,
            HaloClientSecret = haloClientSecret!,
            HaloScopes = scopes
        };
    }

    internal bool VerifyClient(string? clientId, string? clientSecret) {
        if (!Enabled || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret)) {
            return false;
        }
        // Evaluate both comparisons without short-circuiting to avoid leaking which field matched.
        var idMatch = FixedTimeEquals(clientId, ServiceClientId);
        var secretMatch = FixedTimeEquals(clientSecret, ServiceClientSecret);
        return idMatch & secretMatch;
    }

    public override string ToString() => nameof(ClientCredentialsOptions);

    private static bool IsEnabledFlag(string? value) =>
        HttpStartupGuards.IsTruthy(value?.Trim().ToLowerInvariant());

    private static string? ReadValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadSecret(IConfiguration configuration, string name) =>
        ReadValue(SecretEnv.Get(name)) ?? ReadValue(configuration[name]);

    private static bool FixedTimeEquals(string presented, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
