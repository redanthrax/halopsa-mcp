using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

/// <summary>Adds an action; without <see cref="NewStatusId"/> the ticket keeps its current status.</summary>
public record AddActionCommand(
    int TicketId,
    int OutcomeId,
    string? Note = null,
    double? TimeTaken = null,
    int? NewStatusId = null,
    bool HiddenFromUser = true,
    bool SendEmail = false,
    string? EmailTo = null,
    IReadOnlyList<AttachmentUpload>? Attachments = null,
    IReadOnlyDictionary<string, JsonElement>? Fields = null);
