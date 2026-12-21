using System.Security.Cryptography;
using HaloPsaMcp.Modules.Authentication.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class KeyRingTests : IDisposable {
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-keyring-" + Guid.NewGuid().ToString("N"));
    private readonly string? _priorSecret = Environment.GetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName);
    private readonly string? _priorUnencrypted = Environment.GetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv);
    private readonly List<ServiceProvider> _providers = [];

    private IDataProtectionProvider Provider() {
        var services = new ServiceCollection();
        var builder = services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_dir));
        Assert.Equal(DataProtectionKeyRing.Protection.Secret, DataProtectionKeyRing.ProtectKeys(builder));
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<IDataProtectionProvider>();
    }

    [Fact]
    public void Keys_are_written_encrypted_and_read_back_with_the_secret() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "key-ring-secret-for-tests-0123456789abcdef");
        var sealedText = Provider().CreateProtector("p").Protect("halo:session-token");

        var keyXml = string.Concat(Directory.GetFiles(_dir, "key-*.xml").Select(File.ReadAllText));
        Assert.Contains("encryptedKey", keyXml, StringComparison.Ordinal);
        Assert.DoesNotContain("<masterKey", keyXml, StringComparison.Ordinal);
        Assert.Equal("halo:session-token", Provider().CreateProtector("p").Unprotect(sealedText));
    }

    [Fact]
    public void A_different_secret_cannot_read_the_key_ring() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "key-ring-secret-for-tests-0123456789abcdef");
        var sealedText = Provider().CreateProtector("p").Protect("halo:session-token");

        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "some-other-secret-for-tests-0123456789abcd");
        Assert.ThrowsAny<CryptographicException>(() => Provider().CreateProtector("p").Unprotect(sealedText));
    }

    [Fact]
    public void Short_secrets_are_refused() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "too-short");
        Assert.Throws<InvalidOperationException>(DataProtectionKeyRing.LoadSecretKey);
    }

    [Fact]
    public void Http_mode_refuses_an_unencrypted_key_ring_unless_opted_out() {
        if (OperatingSystem.IsWindows()) {
            return;
        }
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, null);
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, null);
        Assert.Contains(DataProtectionKeyRing.SecretEnvName,
            Assert.Throws<InvalidOperationException>(DataProtectionKeyRing.EnsureProtectedForServer).Message, StringComparison.Ordinal);

        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, "1");
        DataProtectionKeyRing.EnsureProtectedForServer();
    }

    [Fact]
    public void Http_mode_starts_with_a_secret() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "key-ring-secret-for-tests-0123456789abcdef");
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, null);
        DataProtectionKeyRing.EnsureProtectedForServer();
    }

    [Fact]
    public void Keys_written_before_encryption_was_configured_are_counted() {
        var services = new ServiceCollection();
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_dir));
        using (var plain = services.BuildServiceProvider()) {
            plain.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Protect("x");
        }
        var status = new KeyRingProtectionStatus(DataProtectionKeyRing.Protection.Secret, _dir);
        Assert.Equal(1, status.CountUnencryptedKeys());

        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, "key-ring-secret-for-tests-0123456789abcdef");
        foreach (var file in Directory.GetFiles(_dir)) {
            File.Delete(file);
        }
        Provider().CreateProtector("p").Protect("x");
        Assert.Equal(0, status.CountUnencryptedKeys());
    }

    public void Dispose() {
        foreach (var provider in _providers) {
            provider.Dispose();
        }
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.SecretEnvName, _priorSecret);
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.UnencryptedEnv, _priorUnencrypted);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
