namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

/// <summary>A field HaloPSA saved with a different value than was sent.</summary>
public sealed record FieldMismatch(string Field, string Requested, string? Actual);
