using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Assets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Assets;

public static class ListAssetsQueryHandler
{
    internal const int MaxUserChecks = 50;

    public static async Task<ListAssetsResult> Handle(
        ListAssetsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();

        if (query.ClientId.HasValue)
        {
            queryParams["client_id"] = query.ClientId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (query.SiteId.HasValue)
        {
            queryParams["site_id"] = query.SiteId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(query.Search))
        {
            queryParams["search"] = query.Search;
        }

        var limit = query.Count;
        if (query.UserId is { } userId)
        {
            // HaloPSA ignores user_id on /Asset; username narrows the list and each asset's users confirm it.
            var user = await client.GetCachedAsync<JsonElement>(
                HaloPsaCacheTier.Entity, $"/api/Users/{userId}", null, [HaloPsaCacheTags.User(userId)], cancellationToken).ConfigureAwait(false);
            queryParams["username"] = HaloPsaJson.String(user, "name")
                ?? throw new ToolInputException($"User {userId} has no name to look up assets by.");
            limit = Math.Min(limit, MaxUserChecks);
        }

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Asset", queryParams, limit, [HaloPsaCacheTags.Assets], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("client_id", query.ClientId)
            .RecheckField("site_id", query.SiteId);

        if (query.UserId is not { } wanted)
        {
            return new ListAssetsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
        }

        var owned = await Task.WhenAll(page.Rows.Select(async row => {
            if (HaloPsaJson.Int(row, "id") is not { } assetId)
            {
                return false;
            }
            var detail = await client.GetCachedAsync<JsonElement>(
                HaloPsaCacheTier.Entity, $"/api/Asset/{assetId}",
                new Dictionary<string, string> { ["includedetails"] = "true" }, [HaloPsaCacheTags.Asset(assetId)], cancellationToken)
                .ConfigureAwait(false);
            return detail.TryGetProperty("users", out var users) && users.ValueKind == JsonValueKind.Array
                && users.EnumerateArray().Any(u => HaloPsaJson.Int(u, "id") == wanted);
        })).ConfigureAwait(false);
        var kept = page.Rows.Where((_, i) => owned[i]).ToList();
        return new ListAssetsResult(kept, page.MoreAvailable, page.DroppedByRecheck + page.Rows.Count - kept.Count,
            $"Each asset was checked against user {wanted} (at most {MaxUserChecks})");
    }
}
