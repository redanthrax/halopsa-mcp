using System.Text.Json;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

namespace HaloPsaMcp.Modules.HaloPsa.Models;

/// <summary>
/// The body of <c>POST /Actions</c>. <c>new_status</c> and <c>sendemail</c> are always sent: an outcome's default
/// status otherwise applies silently, and <c>hiddenfromuser</c> doesn't stop the outcome's email. No
/// <c>dont_do_rules</c>, which would skip every tenant rule.
/// </summary>
public sealed record AddActionRequest(
    [property: JsonPropertyName("ticket_id")] int TicketId,
    [property: JsonPropertyName("outcome_id")] int OutcomeId,
    [property: JsonPropertyName("new_status")] int NewStatus,
    [property: JsonPropertyName("sendemail")] bool SendEmail,
    [property: JsonPropertyName("hiddenfromuser")] bool HiddenFromUser,
    [property: JsonPropertyName("note_html"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonPropertyName("timetaken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TimeTaken = null,
    [property: JsonPropertyName("emailto"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EmailTo = null,
    [property: JsonPropertyName("attachments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AttachmentUpload>? Attachments = null) {
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Fields { get; init; }
}
