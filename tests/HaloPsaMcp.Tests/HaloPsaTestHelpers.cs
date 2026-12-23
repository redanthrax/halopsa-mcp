using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HaloPsaMcp.Tests;

internal static class HaloPsaTestHelpers {
    internal sealed class Fixture : IAsyncDisposable {
        private readonly string _tempDir;
        private readonly ITokenStore _tokenStorage;
        private readonly HaloPsaConfig _baseConfig;
        private readonly HttpClient _httpClient;
        private readonly HaloPsaTokenRefresher _refresher;
        private readonly ILoggerFactory _loggerFactory;
        private readonly McpAuthenticationService _authService;

        public StubHttpHandler Handler { get; }
        public HaloPsaClientFactory Factory { get; }
        public ITokenStore TokenStore => _tokenStorage;
        public HttpContextAccessor ContextAccessor { get; } = new();

        private Fixture(
            string tempDir,
            ITokenStore tokenStorage,
            StubHttpHandler handler,
            HaloPsaConfig baseConfig,
            HttpClient httpClient,
            HaloPsaTokenRefresher refresher,
            ILoggerFactory loggerFactory,
            HaloPsaReadCache? readCache) {
            _tempDir = tempDir;
            _tokenStorage = tokenStorage;
            Handler = handler;
            _baseConfig = baseConfig;
            _httpClient = httpClient;
            _refresher = refresher;
            _loggerFactory = loggerFactory;
            _authService = new McpAuthenticationService(tokenStorage, NullLogger<McpAuthenticationService>.Instance);
            Factory = CreateFactory(readCache);
        }

        public static async Task<Fixture> CreateAsync(
            StubHttpHandler handler, ILoggerFactory? loggerFactory = null, HaloPsaReadCache? readCache = null) {
            var tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var tokenPath = Path.Combine(tempDir, "tokens.json");

            var config = new AppConfig {
                AuthBaseUrl = "http://localhost:3000",
                PublicBaseUrl = "http://localhost:3000",
                HttpPort = 3000,
                HaloPsa = new HaloPsaSettings {
                    Url = "https://test.halopsa.com",
                    ClientId = "test-client",
                    TokenStorePath = tokenPath
                }
            };

            var dp = DataProtectionProvider.Create("HaloPsaMcp.Tests");
            var tokenStorage = new FileTokenStore(
                config, dp, NullLogger<FileTokenStore>.Instance);

            var futureExpiry = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
            await tokenStorage.CreateSessionAsync("halo_access_test", "halo_refresh_test", futureExpiry, desktop: true);

            var httpClient = new HttpClient(handler) {
                BaseAddress = new Uri("https://test.halopsa.com")
            };

            var baseConfig = new HaloPsaConfig {
                Url = config.HaloPsa.Url,
                ClientId = config.HaloPsa.ClientId
            };

            var refresher = new HaloPsaTokenRefresher(
                baseConfig,
                tokenStorage,
                new SingleHttpClientFactory(httpClient),
                NullLogger<HaloPsaTokenRefresher>.Instance);

            return new Fixture(
                tempDir, tokenStorage, handler, baseConfig, httpClient, refresher,
                loggerFactory ?? NullLoggerFactory.Instance, readCache);
        }

        public HaloPsaClientFactory CreateFactory(HaloPsaReadCache? readCache) =>
            new(
                _baseConfig,
                _authService,
                _tokenStorage,
                new SingleHttpClientFactory(_httpClient),
                _refresher,
                _loggerFactory,
                readCache);

        public async Task<HttpContext> SignInAsync(string haloAccessToken) {
            var issued = await _tokenStorage.CreateSessionAsync(
                haloAccessToken, "halo_refresh_" + haloAccessToken, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
            var context = new DefaultHttpContext();
            _authService.StoreSessionInContext(context, issued.SessionId, haloAccessToken, null, null);
            return context;
        }

        public async ValueTask DisposeAsync() {
            _tokenStorage.Dispose();
            await Task.Run(() => {
                try {
                    Directory.Delete(_tempDir, recursive: true);
                } catch {
                    // Best-effort cleanup for temp test dirs.
                }
            }).ConfigureAwait(false);
        }
    }
}
