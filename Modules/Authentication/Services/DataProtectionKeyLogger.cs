using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Logs the active DataProtection key at startup so operators can confirm
/// key rotation on long-lived pods (default 90-day lifetime).
/// </summary>
internal sealed class DataProtectionKeyLogger : IHostedService {
    private readonly IKeyManager _keyManager;
    private readonly ILogger<DataProtectionKeyLogger> _logger;
    private readonly KeyRingProtectionStatus _protection;

    public DataProtectionKeyLogger(IKeyManager keyManager, ILogger<DataProtectionKeyLogger> logger, KeyRingProtectionStatus protection) {
        _keyManager = keyManager;
        _logger = logger;
        _protection = protection;
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        LogProtection();
        var now = DateTimeOffset.UtcNow;
        var keys = _keyManager.GetAllKeys()
            .Where(k => !k.IsRevoked && k.ActivationDate <= now && k.ExpirationDate > now)
            .OrderByDescending(k => k.ActivationDate)
            .ToList();
        var active = keys.FirstOrDefault();
        if (active is null) {
            _logger.LogWarning("DataProtection: no active encryption key found in key ring");
            return Task.CompletedTask;
        }
        _logger.LogInformation(
            "DataProtection active key | id={KeyId} created={CreatedUtc} expires={ExpiresUtc} ringSize={RingSize}",
            active.KeyId,
            active.CreationDate.UtcDateTime.ToString("O"),
            active.ExpirationDate.UtcDateTime.ToString("O"),
            _keyManager.GetAllKeys().Count);
        return Task.CompletedTask;
    }

    private void LogProtection() {
        if (_protection.Protection == DataProtectionKeyRing.Protection.None) {
            _logger.LogWarning("DataProtection keys in {KeyDir} are not encrypted at rest; set {Env} to encrypt them",
                _protection.KeyDir, DataProtectionKeyRing.SecretEnvName);
            return;
        }
        _logger.LogInformation("DataProtection keys in {KeyDir} are encrypted at rest | protection={Protection}",
            _protection.KeyDir, _protection.Protection);
        var unencrypted = _protection.CountUnencryptedKeys();
        if (unencrypted > 0) {
            _logger.LogWarning(
                "{Count} DataProtection keys in {KeyDir} were written unencrypted and stay readable from the data volume until retired; see Key ring encryption in docs/SETUP.md",
                unencrypted, _protection.KeyDir);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
