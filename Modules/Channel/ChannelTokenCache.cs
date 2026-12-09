using System.Security.Cryptography;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using Microsoft.AspNetCore.DataProtection;
using ModelContextProtocol.Authentication;

namespace HaloPsaMcp.Modules.Channel;

internal sealed class ChannelTokenCache : ITokenCache, IDisposable {
    private const string Purpose = "HaloPsaMcp.Channel.Tokens.v1";

    private readonly string _path;
    private readonly IDataProtector _protector;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal ChannelTokenCache(string dataDir) {
        var keyDir = Path.Combine(dataDir, "dp-keys");
        Directory.CreateDirectory(keyDir);
        UnixFilePermissions.TrySetDirectoryUserOnly(dataDir);
        UnixFilePermissions.TrySetDirectoryUserOnly(keyDir);
        _protector = DataProtectionProvider.Create(new DirectoryInfo(keyDir)).CreateProtector(Purpose);
        _path = Path.Combine(dataDir, "tokens.bin");
    }

    public void Dispose() => _gate.Dispose();

    public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            if (!File.Exists(_path)) {
                return null;
            }
            var raw = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<TokenContainer>(_protector.Unprotect(raw));
        } catch (Exception ex) when (ex is CryptographicException or JsonException) {
            return null;
        } finally {
            _gate.Release();
        }
    }

    public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken) {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temp, _protector.Protect(JsonSerializer.Serialize(tokens)), cancellationToken).ConfigureAwait(false);
            UnixFilePermissions.TrySetUserReadWrite(temp);
            File.Move(temp, _path, overwrite: true);
        } finally {
            _gate.Release();
        }
    }
}
