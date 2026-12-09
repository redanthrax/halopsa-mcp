using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Reports;

public static class ListSurveysHandler {
    public static async Task<ListSurveysResult> Handle(
        ListSurveysQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string> {
            ["count"] = Math.Min(query.Count, 100).ToString(CultureInfo.InvariantCulture)
        };

        if (query.TicketId.HasValue) {
            queryParams["ticket_id"] = query.TicketId.Value.ToString(CultureInfo.InvariantCulture);
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/CustomerSatisfaction", queryParams, [HaloPsaCacheTags.Collection("CustomerSatisfaction")], cancellationToken).ConfigureAwait(false);
        return new ListSurveysResult(result);
    }
}