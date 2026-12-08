namespace HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;

public record CreateTimesheetCommand(
    int AgentId,
    string Date,
    string? StartTime,
    string? EndTime,
    int UtcOffset);
