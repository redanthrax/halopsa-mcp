using Microsoft.Extensions.Configuration;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class AppSettingsTests : IDisposable {
    private const string Name = "HALOPSA_APPSETTINGS_TEST";
    private readonly IConfiguration _priorSecrets = AppSettings.UserSecrets;

    public AppSettingsTests() {
        Environment.SetEnvironmentVariable(Name, null);
        AppSettings.UserSecrets = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [Name] = "from-secrets" })
            .Build();
    }

    public void Dispose() {
        Environment.SetEnvironmentVariable(Name, null);
        AppSettings.UserSecrets = _priorSecrets;
    }

    [Fact]
    public void UserSecretsApplyWhenTheEnvironmentLacksTheSetting() {
        Assert.Equal("from-secrets", AppSettings.Get(Name));
        Assert.Equal("from-secrets", SecretEnv.Get(Name));
    }

    [Fact]
    public void EnvironmentOverridesUserSecrets() {
        Environment.SetEnvironmentVariable(Name, "from-env");
        Assert.Equal("from-env", AppSettings.Get(Name));
    }

    [Fact]
    public void ConfigurationBuilderPutsTheEnvironmentAboveUserSecrets() {
        Assert.Equal("from-secrets", new ConfigurationBuilder().AddUserSecretsAndEnvironment().Build()[Name]);
        Environment.SetEnvironmentVariable(Name, "from-env");
        Assert.Equal("from-env", new ConfigurationBuilder().AddUserSecretsAndEnvironment().Build()[Name]);
    }
}
