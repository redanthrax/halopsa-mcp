using System.Text.Json.Serialization;

namespace HaloPsaMcp.Modules.HaloPsa.Models;

public record UpdateTicketRequest(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("summary"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary = null,
    [property: JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Details = null,
    [property: JsonPropertyName("client_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ClientId = null,
    [property: JsonPropertyName("agent_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AgentId = null,
    [property: JsonPropertyName("priority_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PriorityId = null,
    [property: JsonPropertyName("tickettype_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TicketTypeId = null,
    [property: JsonPropertyName("site_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SiteId = null,
    [property: JsonPropertyName("user_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? UserId = null,
    [property: JsonPropertyName("team"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Team = null,
    [property: JsonPropertyName("category_1"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category1 = null,
    [property: JsonPropertyName("category_2"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category2 = null,
    [property: JsonPropertyName("category_3"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category3 = null,
    [property: JsonPropertyName("category_4"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category4 = null,
    [property: JsonPropertyName("impact"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Impact = null,
    [property: JsonPropertyName("urgency"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Urgency = null);
