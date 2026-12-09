using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class ListActionsQueryHandler
{
    public static async Task<ListActionsResult> Handle(
        ListActionsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(query.Count, 1, HaloPsaPaging.MaxLimit);
        var queryParams = new Dictionary<string, string>
        {
            ["ticket_id"] = query.TicketId.ToString(CultureInfo.InvariantCulture),
            // The spec documents only count for /Actions; pageinate comes from the overlay, so send both.
            ["count"] = limit.ToString(CultureInfo.InvariantCulture)
        };

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.Entity, "/api/Actions", queryParams, limit, [HaloPsaCacheTags.Ticket(query.TicketId)], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("ticket_id", query.TicketId);
        return new ListActionsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
