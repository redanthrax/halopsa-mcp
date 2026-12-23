namespace HaloPsaMcp.Modules.Common.Models;

/// <summary>
/// Reads a setting from the environment, falling back to <c>dotnet user-secrets</c>.
/// </summary>
internal static class AppSettings {
    private static IConfiguration? _userSecrets;

    internal static IConfiguration UserSecrets {
        get => _userSecrets ??= new ConfigurationBuilder()
            .AddUserSecrets(typeof(AppSettings).Assembly, optional: true)
            .Build();
        set => _userSecrets = value;
    }

    public static string? Get(string name) =>
        Environment.GetEnvironmentVariable(name) ?? UserSecrets[name];

    public static IConfigurationBuilder AddUserSecretsAndEnvironment(this IConfigurationBuilder builder, string[]? args = null) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddConfiguration(UserSecrets).AddEnvironmentVariables();
        if (args is { Length: > 0 }) {
            builder.AddCommandLine(args);
        }
        return builder;
    }
}
