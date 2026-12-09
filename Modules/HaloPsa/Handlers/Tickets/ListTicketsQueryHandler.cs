using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class ListTicketsQueryHandler
{
    public static async Task<ListTicketsResult> Handle(
        ListTicketsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);

        var queryParams = new Dictionary<string, string>();
        void Add(string name, int? value) {
            if (value is { } v) {
                queryParams[name] = v.ToString(CultureInfo.InvariantCulture);
            }
        }
        Add("status_id", query.Status);
        Add("client_id", query.ClientId);
        Add("site_id", query.SiteId);
        Add("agent_id", query.AgentId);
        Add("user_id", query.UserId);
        Add("requesttype_id", query.TicketTypeId);
        if (query.OpenOnly)
        {
            queryParams["open_only"] = "true";
        }
        if (!string.IsNullOrEmpty(query.Search))
        {
            queryParams["search"] = query.Search;
        }

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Tickets", queryParams, query.Count, [HaloPsaCacheTags.Tickets], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("status_id", query.Status)
            .RecheckField("client_id", query.ClientId)
            .RecheckField("site_id", query.SiteId)
            .RecheckField("agent_id", query.AgentId)
            .RecheckField("user_id", query.UserId)
            .RecheckField("tickettype_id", query.TicketTypeId);
        return new ListTicketsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
