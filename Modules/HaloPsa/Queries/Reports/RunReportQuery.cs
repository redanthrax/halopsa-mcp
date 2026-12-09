namespace HaloPsaMcp.Modules.HaloPsa.Queries.Reports;

/// <summary>
/// Query to run a report
/// </summary>
public record RunReportQuery(
    int Id,
    int Count = 100,
    string? StartDate = null,
    string? EndDate = null,
    int? ReportingPeriod = null,
    int? ClientId = null);
