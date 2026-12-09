using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class QueryLoadErrorTests : IDisposable {
    private const string InvalidColumn = "Invalid SQL Statement. Failed with error: Invalid column name 'Faultidd'.";
    private readonly string? _priorApiCatalog = Environment.GetEnvironmentVariable("HALOPSA_API_CATALOG");

    public QueryLoadErrorTests() => Environment.SetEnvironmentVariable("HALOPSA_API_CATALOG", "off");

    public void Dispose() => Environment.SetEnvironmentVariable("HALOPSA_API_CATALOG", _priorApiCatalog);

    private static string Rejected(string loadError) => JsonSerializer.Serialize(new {
        id = 0,
        available_columns = Array.Empty<object>(),
        sql = "SELECT secret_marker FROM FAULTS",
        report = new { loaded = false, load_error = loadError, rows = Array.Empty<object>() }
    });

    private static StubHttpHandler Halo(string body) => new() {
        Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }
    };

    private static async Task<ExecuteQueryResult> RunHandlerAsync(string body, string sql = "SELECT TOP 5 Faultid FROM FAULTS") {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(Halo(body));
        return await ExecuteQueryQueryHandler.Handle(new ExecuteQueryQuery(sql), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
    }

    [Fact]
    public async Task Load_error_raises_a_HaloPSA_error_with_the_cleaned_message() {
        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() => RunHandlerAsync(Rejected(InvalidColumn + "\n   at Halo.Sql.Run()")));

        Assert.Equal($"{HaloPsaResponseSanitizer.SqlRejectedPrefix}: {InvalidColumn}", ex.Message);
        Assert.True(HaloPsaResponseSanitizer.IsSqlRejection(ex));
        Assert.DoesNotContain("secret_marker", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_error_is_redacted_and_capped() {
        var token = new string('a', 48);
        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() =>
            RunHandlerAsync(Rejected($"Failed near password={token} " + string.Join(" ", Enumerable.Repeat("word", 100)))));

        Assert.DoesNotContain(token, ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("…", ex.Message, StringComparison.Ordinal);
        Assert.True(ex.Message.Length <= HaloPsaResponseSanitizer.SqlRejectedPrefix.Length + 2 + HaloPsaResponseSanitizer.MaxClientErrorChars + 1);
    }

    [Fact]
    public async Task Valid_empty_result_returns_zero_rows() {
        var result = await RunHandlerAsync("""{"id":0,"available_columns":[{"id":0,"name":"Faultid"}],"report":{"loaded":true,"load_error":"","rows":[]}}""");

        Assert.Equal(0, result.Count);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public async Task Tool_reports_load_error_as_a_tool_error_with_hints_and_no_raw_report() {
        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() =>
            InvokeToolAsync(Rejected(InvalidColumn), "SELECT TOP 5 Faultidd FROM FAULTS"));

        Assert.StartsWith($"{HaloPsaResponseSanitizer.SqlRejectedPrefix}: {InvalidColumn}", ex.Message, StringComparison.Ordinal);
        Assert.Contains("did_you_mean=FAULTS.Faultid", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ORDER BY needs TOP N", ex.Message, StringComparison.Ordinal);
        Assert.Contains("halopsa_db_catalog", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_marker", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("load_error", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_reports_a_valid_empty_result_as_zero_rows_without_the_raw_report() {
        var output = await InvokeToolAsync(
            """{"id":0,"sql":"secret_marker","available_columns":[],"report":{"loaded":true,"rows":[]}}""",
            "SELECT TOP 5 Faultid FROM FAULTS");

        Assert.StartsWith("Query returned 0 rows", output, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_marker", output, StringComparison.Ordinal);
    }

    private static async Task<string> InvokeToolAsync(string body, string sql) {
        using var _ = TokenStoreRuntimeTestReset.Scope.WithDefaultFallbackEnabled();
        var tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-query-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            var builder = Host.CreateApplicationBuilder();
            var config = new AppConfig {
                AuthBaseUrl = "http://localhost:3000",
                PublicBaseUrl = "http://localhost:3000",
                HttpPort = 3000,
                HaloPsa = new HaloPsaSettings {
                    Url = "https://test.halopsa.com",
                    ClientId = "test-client",
                    TokenStorePath = Path.Combine(tempDir, "tokens.json")
                }
            };
            builder.Services.AddSingleton(config);
            builder.Services.AddAllModules(builder.Configuration);
            builder.Services.AddHttpClient("halopsa").ConfigurePrimaryHttpMessageHandler(() => Halo(body));
            builder.UseWolverine(WolverineConfiguration.Configure);

            using var host = builder.Build();
            await host.StartAsync();
            try {
                await host.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
                    "halo_access_desktop", "halo_refresh_desktop", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
                return await HaloPsaMcpTools.HalopsaQuery(
                    config,
                    host.Services.GetRequiredService<IMessageBus>(),
                    host.Services.GetRequiredService<SchemaCatalogService>(),
                    sql);
            } finally {
                await host.StopAsync();
            }
        } finally {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
