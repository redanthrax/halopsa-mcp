using System.Security.Cryptography.X509Certificates;
using HaloPsaMcp.Modules.Common.Security;
using Microsoft.AspNetCore.DataProtection;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>Optionally encrypts the DataProtection key ring with a certificate (HALOPSA_DPKEY_CERT_FILE, a PFX).</summary>
internal static class DataProtectionKeyRing {
    internal const string CertFileEnv = "HALOPSA_DPKEY_CERT_FILE";
    internal const string CertPasswordEnv = "HALOPSA_DPKEY_CERT_PASSWORD";

    internal static X509Certificate2? LoadCertificate() {
        var path = Environment.GetEnvironmentVariable(CertFileEnv);
        if (string.IsNullOrWhiteSpace(path)) {
            return null;
        }
        try {
            return X509CertificateLoader.LoadPkcs12FromFile(path, SecretEnv.Get(CertPasswordEnv));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) {
            throw new InvalidOperationException($"Failed to load the key-ring certificate from {CertFileEnv} at '{path}'.", ex);
        }
    }

    internal static IDataProtectionBuilder ProtectKeys(this IDataProtectionBuilder builder, X509Certificate2? certificate) =>
        certificate is null ? builder : builder.ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
}
