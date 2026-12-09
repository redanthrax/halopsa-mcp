using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

/// <summary>Which spec the latest built catalog came from and when it was fetched.</summary>
internal sealed record ApiCatalogPointer {
    public required string SpecHash { get; init; }
    public required DateTimeOffset FetchedAt { get; init; }
    public required string Source { get; init; }
}

/// <summary>Stores built catalogs (gzip JSON) keyed by spec SHA-256, plus a pointer to the latest.</summary>
internal interface IApiCatalogCache {
    string Backend { get; }
    Task<ApiCatalogPointer?> GetLatestAsync(CancellationToken cancellationToken);
    Task<byte[]?> GetAsync(string specHash, CancellationToken cancellationToken);
    Task SetAsync(ApiCatalogPointer pointer, byte[]? catalog, CancellationToken cancellationToken);
}

internal static class ApiCatalogSerializer {
    internal static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) }
    };

    internal static byte[] Compress(ApiCatalogData data) {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)) {
            JsonSerializer.Serialize(gzip, data, JsonOptions);
        }
        return output.ToArray();
    }

    internal static ApiCatalogData? Decompress(byte[] bytes) {
        using var input = new MemoryStream(bytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<ApiCatalogData>(gzip, JsonOptions);
    }

    internal static byte[] SerializePointer(ApiCatalogPointer pointer) =>
        JsonSerializer.SerializeToUtf8Bytes(pointer, JsonOptions);

    internal static ApiCatalogPointer? DeserializePointer(byte[] bytes) =>
        JsonSerializer.Deserialize<ApiCatalogPointer>(bytes, JsonOptions);
}

internal sealed class FileApiCatalogCache : IApiCatalogCache {
    private const string LatestFile = "latest.json";
    private const string Extension = ".json.gz";

    public FileApiCatalogCache(string directory) => Directory = directory;

    public string Directory { get; }

    public string Backend => "file";

    public async Task<ApiCatalogPointer?> GetLatestAsync(CancellationToken cancellationToken) {
        var path = Path.Join(Directory, LatestFile);
        if (!File.Exists(path)) {
            return null;
        }
        return ApiCatalogSerializer.DeserializePointer(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
    }

    public async Task<byte[]?> GetAsync(string specHash, CancellationToken cancellationToken) {
        var path = CatalogPath(specHash);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false) : null;
    }

    public async Task SetAsync(ApiCatalogPointer pointer, byte[]? catalog, CancellationToken cancellationToken) {
        System.IO.Directory.CreateDirectory(Directory);
        if (catalog is not null) {
            await WriteAtomicAsync(CatalogPath(pointer.SpecHash), catalog, cancellationToken).ConfigureAwait(false);
        }
        await WriteAtomicAsync(Path.Join(Directory, LatestFile), ApiCatalogSerializer.SerializePointer(pointer), cancellationToken)
            .ConfigureAwait(false);
        foreach (var stale in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension)) {
            if (!string.Equals(Path.GetFileName(stale), pointer.SpecHash + Extension, StringComparison.OrdinalIgnoreCase)) {
                File.Delete(stale);
            }
        }
    }

    private string CatalogPath(string specHash) {
        if (specHash.Length != 64 || !specHash.All(Uri.IsHexDigit)) {
            throw new ArgumentException("Spec hash must be a SHA-256 hex string.", nameof(specHash));
        }
        return Path.Join(Directory, specHash + Extension);
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken) {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}

internal sealed class RedisApiCatalogCache : IApiCatalogCache {
    internal const string KeyPrefix = "halopsa:api-catalog:";
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private readonly IConnectionMultiplexer _redis;

    public RedisApiCatalogCache(IConnectionMultiplexer redis) => _redis = redis;

    public string Backend => "redis";

    public async Task<ApiCatalogPointer?> GetLatestAsync(CancellationToken cancellationToken) {
        var value = await _redis.GetDatabase().StringGetAsync(KeyPrefix + "latest").ConfigureAwait(false);
        return value.IsNullOrEmpty ? null : ApiCatalogSerializer.DeserializePointer((byte[])value!);
    }

    public async Task<byte[]?> GetAsync(string specHash, CancellationToken cancellationToken) {
        var value = await _redis.GetDatabase().StringGetAsync(KeyPrefix + specHash).ConfigureAwait(false);
        return value.IsNullOrEmpty ? null : (byte[])value!;
    }

    public async Task SetAsync(ApiCatalogPointer pointer, byte[]? catalog, CancellationToken cancellationToken) {
        var db = _redis.GetDatabase();
        if (catalog is not null) {
            await db.StringSetAsync(KeyPrefix + pointer.SpecHash, catalog, Retention).ConfigureAwait(false);
        } else {
            await db.KeyExpireAsync(KeyPrefix + pointer.SpecHash, Retention).ConfigureAwait(false);
        }
        await db.StringSetAsync(KeyPrefix + "latest", ApiCatalogSerializer.SerializePointer(pointer), Retention)
            .ConfigureAwait(false);
    }
}
