using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const string DeleteConfirmationNote =
        "Shows what would be deleted and asks the user first when the client can; otherwise the first call changes nothing and returns " +
        "a confirmation_token: show the preview to the user, then repeat the call with confirm=true and the token.";

    private static readonly string[] DeletePreviewFields = [
        "id", "subject", "summary", "start_date", "end_date", "timetaken", "agent_id", "agent_name", "client_id", "client_name", "ticket_id"
    ];

    private static async Task<string> ConfirmDeleteAsync(
        HaloPsaClient client, McpServer? server, ApiPolicy policy, ApiConfirmationTokens tokens, string endpoint,
        bool confirm, string? confirmationToken, Func<Task<string>> delete, CancellationToken cancellationToken) {
        var target = await DeleteTargetAsync(client, endpoint, cancellationToken).ConfigureAwait(false);
        var preview = new JsonObject {
            ["dry_run"] = true,
            ["request"] = "DELETE " + endpoint,
            ["tier"] = "destructive",
            ["target"] = target
        };
        if (McpInteractions.CanAsk(server)) {
            var prompt = $"Delete this from HaloPSA?\nDELETE {endpoint}\nTarget: {(target is null ? "couldn't be read" : McpInteractions.Describe(target))}";
            var outcome = await McpInteractions.TryConfirmAsync(server, prompt, cancellationToken).ConfigureAwait(false);
            if (outcome == ElicitationOutcome.Confirmed) {
                return await delete().ConfigureAwait(false);
            }
            preview["message"] = outcome == ElicitationOutcome.Declined
                ? "The user declined. Nothing was changed."
                : "Nothing was changed. The confirmation prompt couldn't be shown to the user; try again, or delete it in HaloPSA.";
            return ToJson(preview);
        }
        if (policy.Options.RequireHumanConfirmation) {
            preview["message"] = NoHumanConfirmation;
            return ToJson(preview);
        }
        var decision = await new TokenApiWriteConfirmer(tokens).ConfirmAsync(
            ApiConfirmationBinding.For("DELETE", endpoint, null, client.SessionId), confirm, confirmationToken, cancellationToken).ConfigureAwait(false);
        switch (decision.State) {
            case ApiConfirmationState.Approved:
                return await delete().ConfigureAwait(false);
            case ApiConfirmationState.Rejected:
                throw new ToolInputException(decision.Reason ?? "confirmation rejected");
        }
        preview["message"] = "Nothing was changed. Show this to the user; if they approve, repeat the call with confirm=true and this confirmation_token.";
        preview["confirmation_token"] = decision.Token;
        preview["expires_at"] = decision.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture);
        return ToJson(preview);
    }

    private static async Task<JsonNode?> DeleteTargetAsync(HaloPsaClient client, string endpoint, CancellationToken cancellationToken) {
        try {
            var data = await client.GetAsync<JsonElement>(endpoint, cancellationToken: cancellationToken).ConfigureAwait(false);
            return Trimmed(JsonSerializer.SerializeToNode(TrimFields(HaloPsaJson.First(data) ?? data, DeletePreviewFields)));
        } catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)) {
            return null;
        }
    }
}
