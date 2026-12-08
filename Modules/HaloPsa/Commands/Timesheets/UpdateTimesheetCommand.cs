namespace HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;

public record UpdateTimesheetCommand(
    int Id,
    int UtcOffset,
    string? StartTime,
    string? EndTime,
    bool SubmitApproval,
    bool Approve,
    bool Reject,
    bool RevertApproval);
