using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HaloPsaMcp.Modules.Authentication.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class DataProtectionKeyRingTests : IDisposable {
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-keyring-" + Guid.NewGuid().ToString("N"));

    public DataProtectionKeyRingTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public void Keys_are_written_encrypted_when_a_certificate_is_configured() {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=halopsa-mcp-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = Path.Combine(_dir, "keyring.pfx");
        File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, "pw"));
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.CertFileEnv, pfx);
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.CertPasswordEnv, "pw");
        try {
            var keys = Path.Combine(_dir, "keys");
            var builder = new ServiceCollection().AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keys));
            Assert.Equal(DataProtectionKeyRing.Protection.Certificate, DataProtectionKeyRing.ProtectKeys(builder));
            using var services = builder.Services.BuildServiceProvider();
            var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("t");

            Assert.Equal("secret", protector.Unprotect(protector.Protect("secret")));
            var keyXml = File.ReadAllText(Directory.GetFiles(keys, "key-*.xml").Single());
            Assert.Contains("encryptedSecret", keyXml, StringComparison.Ordinal);
            Assert.DoesNotContain("<masterKey", keyXml, StringComparison.Ordinal);
        } finally {
            Environment.SetEnvironmentVariable(DataProtectionKeyRing.CertFileEnv, null);
            Environment.SetEnvironmentVariable(DataProtectionKeyRing.CertPasswordEnv, null);
        }
    }

    [Fact]
    public void No_certificate_means_no_key_protection() {
        Environment.SetEnvironmentVariable(DataProtectionKeyRing.CertFileEnv, null);
        Assert.Null(DataProtectionKeyRing.LoadCertificate());
    }

    public void Dispose() {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
