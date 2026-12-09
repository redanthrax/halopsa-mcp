using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class ApiCatalogLoaderTests : IAsyncLifetime {
    private const string ServerUrl = "fixture-instance.example.test";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-apicatalog-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new();
    private readonly string? _priorSpecFile = Environment.GetEnvironmentVariable("HALOPSA_SPEC_FILE");
    private readonly string? _priorCatalog = Environment.GetEnvironmentVariable("HALOPSA_API_CATALOG");
    private ConnectionMultiplexer? _redis;
    private int _fetches;

    public async Task InitializeAsync() {
        Directory.CreateDirectory(_tempDir);
        if (!string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            _redis = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
            await DeleteRedisKeysAsync();
        }
    }

    public async Task DisposeAsync() {
        Environment.SetEnvironmentVariable("HALOPSA_SPEC_FILE", _priorSpecFile);
        Environment.SetEnvironmentVariable("HALOPSA_API_CATALOG", _priorCatalog);
        if (_redis is not null) {
            await DeleteRedisKeysAsync();
            await _redis.DisposeAsync();
        }
        Directory.Delete(_tempDir, recursive: true);
    }

    private static string FixtureHash => Convert.ToHexStringLower(SHA256.HashData(ApiCatalogFixture.Spec));

    private StubHttpHandler SpecServer(HttpStatusCode status = HttpStatusCode.OK) => new() {
        Responder = _ => {
            _fetches++;
            return new HttpResponseMessage(status) { Content = new ByteArrayContent(ApiCatalogFixture.Spec) };
        }
    };

    private static StubHttpHandler NoServer() => new() {
        Responder = _ => throw new InvalidOperationException("the spec must not be fetched")
    };

    private ApiCatalogLoader Loader(
        ApiCatalogService service, HttpMessageHandler handler, IApiCatalogCache? cache = null,
        ApiCatalogOptions? options = null, ILoggerFactory? loggers = null) =>
        new(service, ApiCatalogFixture.Overlay, () => cache, new SingleHttpClientFactory(new HttpClient(handler)),
            ApiCatalogFixture.InstanceUrl, options ?? new ApiCatalogOptions(),
            (loggers ?? NullLoggerFactory.Instance).CreateLogger<ApiCatalogLoader>(), _clock);

    [Fact]
    public async Task Fetches_the_public_spec_without_auth_and_loads_the_catalog() {
        var service = new ApiCatalogService();
        var handler = SpecServer();

        var next = await Loader(service, handler).RefreshAsync(CancellationToken.None);

        Assert.Equal(ApiCatalogOptions.DefaultTtl, next);
        Assert.Equal(ApiCatalogFixture.InstanceUrl + "/api/swagger/v2/swagger.json", handler.LastRequest!.RequestUri!.ToString());
        Assert.Null(handler.LastRequest.Headers.Authorization);
        Assert.True(service.IsAvailable);
        var status = service.Status;
        Assert.Equal("loaded", status.State);
        Assert.Equal("remote", status.Source);
        Assert.Equal(21, status.Operations);
        Assert.Equal(FixtureHash, status.SpecHash);
        Assert.Equal("9.8.7.6", status.ApiVersion);
        Assert.NotNull(service.Catalog!.Get("GET /Tickets"));
    }

    [Fact]
    public async Task Fetch_failure_leaves_the_catalog_unavailable_with_one_warning() {
        var service = new ApiCatalogService();
        var loggers = new RecordingLoggerFactory();

        var next = await Loader(service, SpecServer(HttpStatusCode.InternalServerError), loggers: loggers)
            .RefreshAsync(CancellationToken.None);

        Assert.Equal(ApiCatalogOptions.DefaultRetry, next);
        Assert.False(service.IsAvailable);
        Assert.Null(service.Catalog);
        Assert.Equal("unavailable", service.Status.State);
        Assert.Equal("spec request returned HTTP 500", service.Status.LastError);
        Assert.Single(loggers.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Network_errors_never_surface_the_instance_host() {
        var service = new ApiCatalogService();
        var loggers = new RecordingLoggerFactory();
        var handler = new StubHttpHandler {
            Responder = _ => throw new HttpRequestException($"No such host is known. ({ServerUrl}:443)")
        };

        await Loader(service, handler, loggers: loggers).RefreshAsync(CancellationToken.None);

        Assert.Equal("unavailable", service.Status.State);
        Assert.DoesNotContain(ServerUrl, service.Status.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.All(loggers.Entries, e => Assert.DoesNotContain(ServerUrl, e.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Invalid_spec_leaves_the_catalog_unavailable() {
        var service = new ApiCatalogService();
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>login</html>") }
        };

        await Loader(service, handler).RefreshAsync(CancellationToken.None);

        Assert.Equal("spec is not a valid OpenAPI JSON document", service.Status.LastError);
    }

    [Fact]
    public async Task Spec_file_takes_precedence_over_fetching() {
        Environment.SetEnvironmentVariable("HALOPSA_SPEC_FILE", ApiCatalogFixture.SpecPath);
        var options = ApiCatalogOptions.FromEnvironment();
        var service = new ApiCatalogService();

        await Loader(service, NoServer(), options: options).RefreshAsync(CancellationToken.None);

        Assert.Equal(ApiCatalogFixture.SpecPath, options.SpecFile);
        Assert.Equal("file", service.Status.Source);
        Assert.Equal(21, service.Status.Operations);
    }

    [Fact]
    public async Task Missing_spec_file_is_reported_without_throwing() {
        var service = new ApiCatalogService();
        var options = new ApiCatalogOptions { SpecFile = Path.Combine(_tempDir, "missing.json") };

        await Loader(service, NoServer(), options: options).RefreshAsync(CancellationToken.None);

        Assert.Equal("HALOPSA_SPEC_FILE not found", service.Status.LastError);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData("FALSE", false)]
    [InlineData("0", false)]
    public void Catalog_switch_reads_the_environment(string? value, bool enabled) {
        Environment.SetEnvironmentVariable("HALOPSA_API_CATALOG", value);

        Assert.Equal(enabled, ApiCatalogOptions.FromEnvironment().Enabled);
    }

    [Fact]
    public async Task Disabled_catalog_reports_disabled_and_never_fetches() {
        var service = new ApiCatalogService();
        using var hosted = new ApiCatalogHostedService(
            Loader(service, NoServer()), service, new ApiCatalogOptions { Enabled = false }, _clock);

        await hosted.StartAsync(CancellationToken.None);
        await hosted.ExecuteTask!;

        Assert.Equal("disabled", service.Status.State);
    }

    [Fact]
    public async Task File_cache_round_trips_the_built_catalog_keyed_by_spec_hash() {
        var cache = new FileApiCatalogCache(Path.Combine(_tempDir, "api-catalog"));
        await Loader(new ApiCatalogService(), SpecServer(), cache).RefreshAsync(CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(cache.Directory, FixtureHash + ".json.gz")));

        var restarted = new ApiCatalogService();
        var next = await Loader(restarted, NoServer(), cache).RefreshAsync(CancellationToken.None);

        Assert.Equal("cache", restarted.Status.Source);
        Assert.Equal("file", restarted.Status.CacheBackend);
        Assert.Equal(21, restarted.Status.Operations);
        Assert.Equal(ApiCatalogOptions.DefaultTtl, next);
        Assert.Equal(["GET /Tickets/{id}"], restarted.Catalog!.Match("/api/Tickets/5", "GET").Select(m => m.Operation.Id));
        Assert.Equal(1, _fetches);
    }

    [Fact]
    public async Task Expired_cache_refetches_and_reuses_the_catalog_when_the_hash_is_unchanged() {
        var cache = new FileApiCatalogCache(Path.Combine(_tempDir, "api-catalog"));
        await Loader(new ApiCatalogService(), SpecServer(), cache).RefreshAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(25));

        var restarted = new ApiCatalogService();
        await Loader(restarted, SpecServer(), cache).RefreshAsync(CancellationToken.None);

        Assert.Equal(2, _fetches);
        Assert.Equal("remote", restarted.Status.Source);
        Assert.Equal(_clock.GetUtcNow(), (await cache.GetLatestAsync(CancellationToken.None))!.FetchedAt);
        Assert.Single(Directory.GetFiles(cache.Directory, "*.json.gz"));
    }

    [Fact]
    public async Task Fetch_failure_after_a_cached_load_keeps_serving_the_cached_catalog() {
        var cache = new FileApiCatalogCache(Path.Combine(_tempDir, "api-catalog"));
        await Loader(new ApiCatalogService(), SpecServer(), cache).RefreshAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(25));

        var restarted = new ApiCatalogService();
        await Loader(restarted, SpecServer(HttpStatusCode.BadGateway), cache).RefreshAsync(CancellationToken.None);

        Assert.True(restarted.IsAvailable);
        Assert.Equal("loaded", restarted.Status.State);
        Assert.Equal("spec request returned HTTP 502", restarted.Status.LastError);
    }

    [Fact]
    public async Task Persisted_catalog_never_contains_servers_or_the_instance_url() {
        var cache = new FileApiCatalogCache(Path.Combine(_tempDir, "api-catalog"));
        await Loader(new ApiCatalogService(), SpecServer(), cache).RefreshAsync(CancellationToken.None);

        foreach (var file in Directory.GetFiles(cache.Directory)) {
            var text = file.EndsWith(".gz", StringComparison.Ordinal) ? Gunzip(await File.ReadAllBytesAsync(file)) : await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(ServerUrl, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("servers", text, StringComparison.OrdinalIgnoreCase);
        }
        var catalogText = Gunzip(await File.ReadAllBytesAsync(Path.Combine(cache.Directory, FixtureHash + ".json.gz")));
        Assert.Contains("{instance}/docs", catalogText, StringComparison.Ordinal);
    }

    [RedisFact]
    public async Task Redis_cache_round_trips_the_built_catalog_keyed_by_spec_hash() {
        var cache = new RedisApiCatalogCache(_redis!);
        await Loader(new ApiCatalogService(), SpecServer(), cache).RefreshAsync(CancellationToken.None);

        var db = _redis!.GetDatabase();
        var stored = await db.StringGetAsync(RedisApiCatalogCache.KeyPrefix + FixtureHash);
        Assert.False(stored.IsNullOrEmpty);
        Assert.NotNull(await db.KeyTimeToLiveAsync(RedisApiCatalogCache.KeyPrefix + FixtureHash));
        var text = Gunzip((byte[])stored!);
        Assert.DoesNotContain(ServerUrl, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("servers", text, StringComparison.OrdinalIgnoreCase);

        var replica = new ApiCatalogService();
        await Loader(replica, NoServer(), new RedisApiCatalogCache(_redis)).RefreshAsync(CancellationToken.None);

        Assert.Equal("cache", replica.Status.Source);
        Assert.Equal("redis", replica.Status.CacheBackend);
        Assert.Equal(FixtureHash, replica.Status.SpecHash);
        Assert.Equal(1, _fetches);
    }

    private static string Gunzip(byte[] bytes) {
        using var input = new MemoryStream(bytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private async Task DeleteRedisKeysAsync() {
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);
        var db = _redis.GetDatabase();
        await foreach (var key in server.KeysAsync(db.Database, RedisApiCatalogCache.KeyPrefix + "*")) {
            await db.KeyDeleteAsync(key);
        }
    }
}
