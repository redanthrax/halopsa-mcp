using System.Text.Json.Serialization;

namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

/// <summary>A file in the form HaloPSA saves: <c>data_base64</c> holds a data URI.</summary>
public sealed record AttachmentUpload(
    [property: JsonPropertyName("filename")] string FileName,
    [property: JsonPropertyName("data_base64")] string DataBase64,
    [property: JsonPropertyName("ticket_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TicketId = null,
    [property: JsonPropertyName("showforusers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ShowForUsers = null);
