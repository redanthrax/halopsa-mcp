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
        var ticketPath = $"/api/Tickets/{query.TicketId}";
        var ticket = await client.GetAsync<JsonElement>(ticketPath, cancellationToken: cancellationToken).ConfigureAwait(false);
        var before = HaloPsaJson.Int(ticket, "status_id");
        var target = query.NewStatusId ?? before
            ?? throw new ToolInputException($"Ticket {query.TicketId}'s current status couldn't be read; pass new_status_id.");
        var emailTo = string.IsNullOrWhiteSpace(query.EmailTo) ? null : query.EmailTo.Trim();
        var sendEmail = query.SendEmail || emailTo is not null;

        var fields = query.Fields is { Count: > 0 } given
            ? new Dictionary<string, JsonElement>(given, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var outcome = await OutcomeFields.LoadAsync(client, query.OutcomeId, cancellationToken).ConfigureAwait(false);
        var mandatory = outcome is { } definition ? OutcomeFields.Read(definition).Where(f => f.Mandatory).ToList() : [];
        FillCategoriesFromTicket(mandatory, fields, ticket);
        var missing = mandatory.Where(f => !IsProvided(f, query, fields)).ToList();
        if (missing.Count > 0) {
            throw new ToolInputException(
                $"Outcome {query.OutcomeId} requires {OutcomeFields.Describe(missing)}; nothing was saved. " +
                "Categories take text values from halopsa_list_lookups kind=category with that list number.");
        }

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
                Attachments: query.Attachments is { Count: > 0 } files ? files : null) { Fields = fields.Count > 0 ? fields : null }
        };
        JsonElement result;
        try {
            result = await client.PostAsync<JsonElement>("/api/Actions", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest
                                               && ex.Message.Contains("mandatory", StringComparison.OrdinalIgnoreCase)) {
            var required = outcome is { } known ? OutcomeFields.Read(known).Where(f => f.Mandatory).ToList() : [];
            throw new HaloPsaApiException(ex.Message.TrimEnd('.') + (required.Count > 0
                ? $". Outcome {query.OutcomeId}'s mandatory fields: {OutcomeFields.Describe(required)}."
                : ". halopsa_get_outcome lists the outcome's fields."), HttpStatusCode.BadRequest);
        }
        await client.InvalidateCacheAsync(
            [HaloPsaCacheTags.Ticket(query.TicketId), HaloPsaCacheTags.Tickets, HaloPsaCacheTags.Timesheets],
            cancellationToken).ConfigureAwait(false);

        var after = target == before
            ? before
            : HaloPsaJson.Int(
                await client.GetAsync<JsonElement>(ticketPath, cancellationToken: cancellationToken).ConfigureAwait(false), "status_id");
        return new AddActionResult(result, before, target, after, sendEmail);
    }

    private static void FillCategoriesFromTicket(List<OutcomeField> mandatory, Dictionary<string, JsonElement> fields, JsonElement ticket) {
        var fromTicket = mandatory
            .Select(f => f.Parameter)
            .OfType<string>()
            .Where(p => p.StartsWith("category_", StringComparison.Ordinal) && !fields.ContainsKey("new_category" + p[^1]))
            .Select(p => (Field: "new_category" + p[^1], Value: HaloPsaJson.String(ticket, p)))
            .Where(c => !string.IsNullOrWhiteSpace(c.Value))
            .ToList();
        foreach (var (field, value) in fromTicket) {
            fields[field] = JsonSerializer.SerializeToElement(value);
        }
    }

    private static bool IsProvided(OutcomeField field, AddActionCommand query, Dictionary<string, JsonElement> fields) =>
        field.Parameter switch {
            null => true,
            "note" => !string.IsNullOrWhiteSpace(query.Note),
            "time_taken" => query.TimeTaken is not null,
            "email_to" => !string.IsNullOrWhiteSpace(query.EmailTo),
            "new_status_id" => true,
            _ => fields.TryGetValue(field.ActionField!, out var value)
                 && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                 && !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()))
        };
}
