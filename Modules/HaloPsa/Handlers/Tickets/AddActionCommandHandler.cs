using System.Net;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class AddActionCommandHandler
{
    public static async Task<AddActionResult> Handle(
        AddActionCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        return await ApplyAsync(client, query, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<AddActionResult> ApplyAsync(HaloPsaClient client, AddActionCommand query, CancellationToken cancellationToken)
    {
        var ticketPath = $"/api/Tickets/{query.TicketId}";
        var ticket = await client.GetAsync<JsonElement>(ticketPath, cancellationToken: cancellationToken).ConfigureAwait(false);
        var before = HaloPsaJson.Int(ticket, "status_id");
        var target = query.NewStatusId ?? before
            ?? throw new ToolInputException($"Ticket {query.TicketId}'s current status couldn't be read; pass new_status_id.");
        var emailTo = string.IsNullOrWhiteSpace(query.EmailTo) ? null : query.EmailTo.Trim();
        var sendEmail = query.SendEmail || emailTo is not null;

        var fields = query.Fields is { Count: > 0 } given ? new Dictionary<string, JsonElement>(given, StringComparer.OrdinalIgnoreCase) : null;

        var payload = new[] {
            new AddActionRequest(
                TicketId: query.TicketId,
                OutcomeId: query.OutcomeId,
                NewStatus: target,
                SendEmail: sendEmail,
                HiddenFromUser: query.HiddenFromUser,
                Note: NoteHtml.From(query.Note),
                TimeTaken: query.TimeTaken,
                EmailTo: emailTo,
                Attachments: query.Attachments is { Count: > 0 } files ? files : null) { Fields = fields }
        };
        JsonElement result;
        try {
            result = await client.PostAsync<JsonElement>("/api/Actions", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest
                                               && ex.Message.Contains("mandatory", StringComparison.OrdinalIgnoreCase)) {
            var outcome = await OutcomeFields.LoadAsync(client, query.OutcomeId, cancellationToken).ConfigureAwait(false);
            var flagged = outcome is { } known ? OutcomeFields.Read(known).Where(f => f.MandatoryOnForm).ToList() : [];
            throw new HaloPsaApiException(ex.Message.TrimEnd('.') + (flagged.Count > 0
                ? $". Outcome {query.OutcomeId} marks these as mandatory: {OutcomeFields.Describe(flagged)}."
                : ". halopsa_get_outcome lists the outcome's fields."), HttpStatusCode.BadRequest);
        }
        await client.InvalidateCacheAsync(
            [HaloPsaCacheTags.Actions, HaloPsaCacheTags.Ticket(query.TicketId), HaloPsaCacheTags.Tickets,
             HaloPsaCacheTags.Resource(HaloPsaCacheTags.TimesheetArea)],
            cancellationToken).ConfigureAwait(false);

        var after = target == before
            ? before
            : HaloPsaJson.Int(
                await client.GetAsync<JsonElement>(ticketPath, cancellationToken: cancellationToken).ConfigureAwait(false), "status_id");
        return new AddActionResult(result, before, target, after, sendEmail);
    }
}
