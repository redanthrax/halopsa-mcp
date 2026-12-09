using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Reports;

public static class ListSurveysHandler {
    public static async Task<ListSurveysResult> Handle(
        ListSurveysQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(query.Count, 1, HaloPsaPaging.MaxLimit);

        // GET /Feedback takes no filters or paging: it returns every response.
        var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/Feedback", null,
            [HaloPsaCacheTags.Collection("Feedback")], cancellationToken).ConfigureAwait(false);
        var matching = HaloPsaJson.Rows(data)
            .Where(row => query.TicketId is not { } ticketId || HaloPsaJson.Int(row, "ticket_id") == ticketId)
            .OrderByDescending(row => HaloPsaJson.Int(row, "id") ?? 0)
            .ToList();
        return new ListSurveysResult([.. matching.Take(limit)], matching.Count > limit, 0);
    }
}
