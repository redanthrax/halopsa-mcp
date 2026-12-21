using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using HaloPsaMcp.Modules.Common.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Encrypts the DataProtection key ring at rest: with a certificate (HALOPSA_DPKEY_CERT_FILE), else a secret
/// (HALOPSA_DPKEY_SECRET), else DPAPI on Windows. HTTP mode refuses to start without one of these unless
/// HALOPSA_DPKEY_UNENCRYPTED=1.
/// </summary>
internal static class DataProtectionKeyRing {
    internal const string CertFileEnv = "HALOPSA_DPKEY_CERT_FILE";
    internal const string CertPasswordEnv = "HALOPSA_DPKEY_CERT_PASSWORD";
    internal const string SecretEnvName = "HALOPSA_DPKEY_SECRET";
    internal const string UnencryptedEnv = "HALOPSA_DPKEY_UNENCRYPTED";
    internal const int MinSecretLength = 32;

    internal enum Protection { Certificate, Secret, Dpapi, None }

    internal static X509Certificate2? LoadCertificate() {
        var path = Environment.GetEnvironmentVariable(CertFileEnv);
        if (string.IsNullOrWhiteSpace(path)) {
            return null;
        }
        try {
            return X509CertificateLoader.LoadPkcs12FromFile(path, SecretEnv.Get(CertPasswordEnv));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) {
            throw new InvalidOperationException($"Failed to load the key-ring certificate from {CertFileEnv} at '{path}'.", ex);
        }
    }

    internal static byte[]? LoadSecretKey() {
        var secret = SecretEnv.Get(SecretEnvName);
        if (string.IsNullOrEmpty(secret)) {
            return null;
        }
        if (secret.Length < MinSecretLength) {
            throw new InvalidOperationException($"{SecretEnvName} must be at least {MinSecretLength} characters (e.g. openssl rand -hex 32).");
        }
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32,
            info: Encoding.ASCII.GetBytes("HaloPsaMcp.DataProtection.KeyRing.v1"));
    }

    /// <summary>Configures key-ring encryption and returns which protection is in force.</summary>
    internal static Protection ProtectKeys(IDataProtectionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        if (LoadCertificate() is { } certificate) {
            builder.ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
            return Protection.Certificate;
        }
        if (LoadSecretKey() is { } key) {
            builder.Services.AddSingleton(new SecretKeyRingKey(key));
            builder.Services.Configure<KeyManagementOptions>(o => o.XmlEncryptor = new SecretKeyRingEncryptor(key));
            return Protection.Secret;
        }
        if (OperatingSystem.IsWindows()) {
            builder.ProtectKeysWithDpapi();
            return Protection.Dpapi;
        }
        return Protection.None;
    }

    /// <summary>Throws in HTTP mode when nothing would encrypt the key ring and the operator hasn't opted out.</summary>
    internal static void EnsureProtectedForServer() {
        var configured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CertFileEnv))
            || SecretEnv.IsSet(SecretEnvName)
            || OperatingSystem.IsWindows();
        if (!configured && !HttpStartupGuards.IsTruthy(Environment.GetEnvironmentVariable(UnencryptedEnv))) {
            throw new InvalidOperationException(
                "Refusing to start in HTTP mode with the DataProtection key ring unencrypted: anyone who can read the data volume " +
                $"could decrypt every stored HaloPSA session. Set {SecretEnvName} (or {SecretEnvName}_FILE, at least " +
                $"{MinSecretLength} characters) or {CertFileEnv}. {UnencryptedEnv}=1 skips this check (local testing only).");
        }
    }
}

internal sealed record SecretKeyRingKey(byte[] Key);

internal sealed record KeyRingProtectionStatus(DataProtectionKeyRing.Protection Protection, string KeyDir) {
    internal int CountUnencryptedKeys() {
        try {
            return Directory.EnumerateFiles(KeyDir, "key-*.xml")
                .Count(f => File.ReadAllText(f).Contains("<masterKey", StringComparison.Ordinal));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return 0;
        }
    }
}

/// <summary>AES-256-GCM over each key's XML, with a key derived from HALOPSA_DPKEY_SECRET.</summary>
internal sealed class SecretKeyRingEncryptor(byte[] key) : IXmlEncryptor {
    internal static readonly byte[] Aad = Encoding.ASCII.GetBytes("halopsa-mcp-keyring-v1");

    public EncryptedXmlInfo Encrypt(XElement plaintextElement) {
        ArgumentNullException.ThrowIfNull(plaintextElement);
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        var ciphertext = new byte[plaintext.Length];
        using (var aes = new AesGcm(key, tag.Length)) {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Aad);
        }
        var element = new XElement("encryptedKey", new XAttribute("v", "1"), Convert.ToBase64String([.. nonce, .. tag, .. ciphertext]));
        return new EncryptedXmlInfo(element, typeof(SecretKeyRingDecryptor));
    }
}

internal sealed class SecretKeyRingDecryptor(IServiceProvider services) : IXmlDecryptor {
    public XElement Decrypt(XElement encryptedElement) {
        ArgumentNullException.ThrowIfNull(encryptedElement);
        var key = services.GetService<SecretKeyRingKey>()
            ?? throw new InvalidOperationException($"The key ring is encrypted with {DataProtectionKeyRing.SecretEnvName}, which isn't set.");
        var blob = Convert.FromBase64String(encryptedElement.Value);
        var nonceSize = AesGcm.NonceByteSizes.MaxSize;
        var tagSize = AesGcm.TagByteSizes.MaxSize;
        var plaintext = new byte[blob.Length - nonceSize - tagSize];
        using (var aes = new AesGcm(key.Key, tagSize)) {
            aes.Decrypt(blob.AsSpan(0, nonceSize), blob.AsSpan(nonceSize + tagSize), blob.AsSpan(nonceSize, tagSize), plaintext, SecretKeyRingEncryptor.Aad);
        }
        return XElement.Parse(Encoding.UTF8.GetString(plaintext));
    }
}
