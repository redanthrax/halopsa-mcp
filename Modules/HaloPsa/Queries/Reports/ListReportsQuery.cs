namespace HaloPsaMcp.Modules.HaloPsa.Queries.Reports;

/// <summary>
/// Query to list reports
/// </summary>
public record ListReportsQuery(int Count = 10, string? Search = null);
