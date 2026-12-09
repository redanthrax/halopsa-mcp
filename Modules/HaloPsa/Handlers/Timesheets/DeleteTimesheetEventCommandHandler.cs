using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class DeleteTimesheetEventCommandHandler {
    public static async Task<DeleteTimesheetEventResult> Handle(
        DeleteTimesheetEventCommand command,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        await client.DeleteAsync($"/api/TimesheetEvent/{command.Id}", cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync([
            HaloPsaCacheTags.TimesheetEvents,
            HaloPsaCacheTags.Entity(HaloPsaCacheTags.TimesheetEventArea, command.Id),
            HaloPsaCacheTags.Resource(HaloPsaCacheTags.TimesheetArea)
        ], cancellationToken).ConfigureAwait(false);
        return new DeleteTimesheetEventResult(command.Id);
    }
}
