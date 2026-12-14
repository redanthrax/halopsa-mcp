#pragma warning disable IDE0005
using HaloPsaMcp.Modules.Authentication.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
#pragma warning restore IDE0005

namespace HaloPsaMcp.Modules.Authentication;

/// <summary>
/// Authentication module registration — OAuth, DCR store, token storage,
/// background cleanup, and DataProtection.
/// </summary>
internal class AuthenticationModuleRegistrar : IModuleRegistrar {
    public int Priority => 2;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        services.AddRedisConnectionIfNeeded(configuration);

        // DataProtection (encrypts tokens.json + clients.json at rest).
        // Keys persisted to ./data/dp-keys so they survive restarts.
        var keyDir = Environment.GetEnvironmentVariable("HALOPSA_DPKEY_DIR") ?? "./data/dp-keys";
        Directory.CreateDirectory(keyDir);
        UnixFilePermissions.TrySetDirectoryUserOnly(keyDir);
        var keyCertificate = DataProtectionKeyRing.LoadCertificate();
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keyDir))
            .ProtectKeys(keyCertificate);
        if (keyCertificate is null) {
            Serilog.Log.Information("DataProtection keys in {KeyDir} are not encrypted at rest; set {Env} to protect them with a certificate",
                keyDir, DataProtectionKeyRing.CertFileEnv);
        }

        services.AddTokenStore();
        services.AddOAuthFlowStore();
        services.AddSingleton(ClientCredentialsOptions.FromConfiguration(configuration));
        services.AddSingleton<ClientRegistrationStore>();
        services.AddSingleton<McpAuthenticationService>();
        services.AddHostedService<CleanupHostedService>();
        services.AddHostedService<DataProtectionKeyLogger>();
        services.AddHttpContextAccessor();
    }
}
