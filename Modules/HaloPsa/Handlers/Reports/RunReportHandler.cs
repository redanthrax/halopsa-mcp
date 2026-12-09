using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Reports;

public static class RunReportHandler {
    public static async Task<RunReportResult> Handle(
        RunReportQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var endpoint = $"/api/Report/{query.Id}";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["loadreport"] = "true" };
        Add(parameters, "reportingperiodstartdate", query.StartDate);
        Add(parameters, "reportingperiodenddate", query.EndDate);
        Add(parameters, "reportingperiod", query.ReportingPeriod?.ToString(CultureInfo.InvariantCulture));
        Add(parameters, "client_id", query.ClientId?.ToString(CultureInfo.InvariantCulture));

        var loaded = await client.CachedAsync(
            HaloPsaCacheTier.List, "GET " + endpoint, HaloPsaReadCache.CanonicalQuery(parameters),
            [HaloPsaCacheTags.Sql, HaloPsaCacheTags.Entity("Report", query.Id)],
            async ct => LoadedRows(query.Id, await client.GetAsync<JsonElement>(endpoint, parameters, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);

        var limit = Math.Clamp(query.Count, 1, HaloPsaPaging.MaxLimit);
        var rows = loaded.GetProperty("rows").EnumerateArray().ToList();
        return new RunReportResult([.. rows.Take(limit)], rows.Count > limit, HaloPsaJson.String(loaded, "name"));
    }

    internal static JsonElement LoadedRows(int reportId, JsonElement data) {
        var report = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("report", out var r) && r.ValueKind == JsonValueKind.Object
            ? r
            : throw new HaloPsaApiException($"HaloPSA returned report {reportId} without its data.");
        if (HaloPsaJson.Bool(report, "loaded") == false) {
            throw HaloPsaResponseSanitizer.ReportNotLoaded(reportId, HaloPsaJson.String(report, "load_error"));
        }
        var rows = report.TryGetProperty("rows", out var found) && found.ValueKind == JsonValueKind.Array ? found : JsonElement.Parse("[]");
        return JsonSerializer.SerializeToElement(new { name = HaloPsaJson.String(data, "name"), rows });
    }

    private static void Add(Dictionary<string, string> parameters, string name, string? value) {
        if (!string.IsNullOrWhiteSpace(value)) {
            parameters[name] = value.Trim();
        }
    }
}
