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
        var ticketPath = $"/api/Tickets/{query.TicketId}";
        var before = HaloPsaJson.Int(
            await client.GetAsync<JsonElement>(ticketPath, cancellationToken: cancellationToken).ConfigureAwait(false), "status_id");
        var target = query.NewStatusId ?? before
            ?? throw new ToolInputException($"Ticket {query.TicketId}'s current status couldn't be read; pass new_status_id.");
        var emailTo = string.IsNullOrWhiteSpace(query.EmailTo) ? null : query.EmailTo.Trim();
        var sendEmail = query.SendEmail || emailTo is not null;

        var payload = new[] {
            new AddActionRequest(
                TicketId: query.TicketId,
                OutcomeId: query.OutcomeId,
                NewStatus: target,
                SendEmail: sendEmail,
                HiddenFromUser: query.HiddenFromUser,
                Note: query.Note,
                TimeTaken: query.TimeTaken,
                EmailTo: emailTo,
                Attachments: query.Attachments is { Count: > 0 } files ? files : null)
        };
        var result = await client.PostAsync<JsonElement>("/api/Actions", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync(
            [HaloPsaCacheTags.Ticket(query.TicketId), HaloPsaCacheTags.Tickets, HaloPsaCacheTags.Timesheets],
            cancellationToken).ConfigureAwait(false);

        var after = target == before
            ? before
            : HaloPsaJson.Int(
                await client.GetAsync<JsonElement>(ticketPath, cancellationToken: cancellationToken).ConfigureAwait(false), "status_id");
        return new AddActionResult(result, before, target, after, sendEmail);
    }
}
