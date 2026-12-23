using HaloPsaMcp.Modules.HaloPsa.RawApi;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaQueryDescription)]
    public static async Task<string> HalopsaQuery(
        AppConfig appConfig,
        IMessageBus bus,
        SchemaCatalogService catalog,
        [Description("SQL SELECT query. Must include TOP N to limit results.")] string sql,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        try {
            McpInteractions.ReportProgress(progress, 0, 1, "Executing HaloPSA reporting SQL query...");
            var result = await bus.InvokeAsync<ExecuteQueryResult>(new ExecuteQueryQuery(sql), cts.Token).ConfigureAwait(false);
            if (result == null) {
                return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
            }
            McpInteractions.ReportProgress(progress, 1, 1, $"Query returned {result.Count} rows");

            var jsonResponse = JsonSerializer.Serialize(ApiRedactor.RedactRows(result.Rows), IndentedJsonOptions);
            var responseSizeKB = Encoding.UTF8.GetByteCount(jsonResponse) / 1024.0;

            string sizeWarning = "";
            if (responseSizeKB > 500) {
                sizeWarning = "\n\n" + string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.LargeResponseWarningFormat, responseSizeKB);
            } else if (responseSizeKB > 100) {
                sizeWarning = "\n\n" + string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.MediumResponseWarningFormat, responseSizeKB);
            }

            string rowCountInfo = result.Count == 1 ? "1 row" : $"{result.Count} rows";
            return string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.QueryResultFormat, rowCountInfo, sizeWarning, jsonResponse);
        } catch (UnauthorizedAccessException) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        } catch (HaloPsaApiException ex) when (HaloPsaResponseSanitizer.IsSqlRejection(ex)) {
            throw new HaloPsaApiException(
                ex.Message + HaloPsaMcpConstants.BuildColumnHint(ex.Message, sql, catalog) + HaloPsaMcpConstants.SqlRejectedHint, ex);
        } catch (TaskCanceledException) {
            return HaloPsaMcpConstants.QueryTimeoutMessage;
        } catch (HttpRequestException ex) when (HaloPsaResponseSanitizer.IsTokenRefreshFailure(ex)) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        } catch (Exception ex) {
            var hint = HaloPsaMcpConstants.BuildColumnHint(ex.Message, sql, catalog);
            return string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.QueryFailedFormat, ex.Message)
                + hint
                + $"\nlogin_url={HaloPsaMcpConstants.GetLoginUrl(appConfig)}";
        }
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaGetSchemaDescription)]
    public static async Task<string> HalopsaGetSchema(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        var statusList = new List<StatusInfo>();
        var agentList = new List<AgentInfo>();

        try {
            var statuses = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, "/api/Status",
                new Dictionary<string, string> { ["type"] = "0" }, [HaloPsaCacheTags.Collection("Status")], cancellationToken).ConfigureAwait(false);
            if (statuses.ValueKind == JsonValueKind.Array) {
                foreach (var s in statuses.EnumerateArray()) {
                    statusList.Add(new StatusInfo(
                        s.TryGetProperty("id", out var id) ? id.GetInt32() : 0,
                        s.TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""
                    ));
                }
            }

            var agents = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, "/api/Agent",
                new Dictionary<string, string> { ["count"] = "100" }, [HaloPsaCacheTags.Collection("Agent")], cancellationToken).ConfigureAwait(false);
            if (agents.ValueKind == JsonValueKind.Array) {
                foreach (var a in agents.EnumerateArray()) {
                    agentList.Add(new AgentInfo(
                        a.TryGetProperty("id", out var id) ? id.GetInt32() : 0,
                        a.TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""
                    ));
                }
            }
        } catch {
            // Non-fatal: return schema without live lookups
        }

        var statusListText = string.Join("\n", statusList.Select(s => $"- {s.Id}: {s.Name}"));
        var agentListText = string.Join("\n", agentList.Select(a => $"- {a.Id}: {a.Name}"));

        var tablesText = string.Join("\n\n", HaloPsaSchema.CommonTables.Select(kvp =>
            $"### {kvp.Key} ({kvp.Value.Description})\n**Key columns:** {string.Join(", ", kvp.Value.KeyColumns)}"));

        var examplesText = string.Join("\n\n", HaloPsaSchema.ExampleQueries.Select((q, i) =>
            $"### Example {i + 1}\n```sql\n{q}\n```"));

        return string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.SchemaFormat,
            string.Join("\n", HaloPsaSchema.ImportantNotes.Select(n => $"- {n}")),
            statusListText,
            agentListText,
            tablesText,
            examplesText);
    }
}
