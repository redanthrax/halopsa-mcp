using System.Text.Json;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

namespace HaloPsaMcp.Modules.HaloPsa.Models;

/// <summary>
/// Request model for creating a new ticket
/// </summary>
public class CreateTicketRequest
{
    /// <summary>
    /// The ticket summary or title.
    /// </summary>
    [JsonPropertyName("summary")]
    public required string Summary { get; set; }
    /// <summary>
    /// The ticket details or description.
    /// </summary>
    [JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Details { get; set; }
    /// <summary>
    /// The client ID associated with the ticket.
    /// </summary>
    [JsonPropertyName("client_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ClientId { get; set; }
    /// <summary>
    /// The agent ID assigned to the ticket.
    /// </summary>
    [JsonPropertyName("agent_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AgentId { get; set; }
    /// <summary>
    /// The status ID of the ticket.
    /// </summary>
    [JsonPropertyName("status_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StatusId { get; set; }
    /// <summary>
    /// The priority ID of the ticket.
    /// </summary>
    [JsonPropertyName("priority_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PriorityId { get; set; }
    /// <summary>
    /// The ticket type ID.
    /// </summary>
    [JsonPropertyName("tickettype_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TicketTypeId { get; set; }
    /// <summary>
    /// The site ID associated with the ticket.
    /// </summary>
    [JsonPropertyName("site_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SiteId { get; set; }
    /// <summary>
    /// The first-level category name.
    /// </summary>
    [JsonPropertyName("category_1"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; set; }
    /// <summary>
    /// The impact value.
    /// </summary>
    [JsonPropertyName("impact"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Impact { get; set; }

    [JsonPropertyName("user_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UserId { get; set; }

    [JsonPropertyName("team"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Team { get; set; }

    [JsonPropertyName("category_2"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category2 { get; set; }

    [JsonPropertyName("category_3"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category3 { get; set; }

    [JsonPropertyName("category_4"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category4 { get; set; }

    [JsonPropertyName("urgency"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Urgency { get; set; }

    [JsonPropertyName("sendack")]
    public bool SendAck { get; set; }

    [JsonPropertyName("customfields"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? CustomFields { get; set; }

    [JsonPropertyName("attachments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AttachmentUpload>? Attachments { get; set; }
}
