using System.Net;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

internal static class SignedInAgent {
    internal static async Task<int> IdAsync(HaloPsaClient client, CancellationToken cancellationToken) {
        JsonElement me;
        try {
            me = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Agent/me", null,
                [HaloPsaCacheTags.Collection("Agent")], cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) {
            throw new ToolInputException("pass agent_id: the signed-in account isn't an agent");
        }
        return me.ValueKind == JsonValueKind.Object && me.TryGetProperty("id", out var id) && id.TryGetInt32(out var value) && value > 0
            ? value
            : throw new ToolInputException("pass agent_id: HaloPSA didn't say which agent is signed in");
    }
}
