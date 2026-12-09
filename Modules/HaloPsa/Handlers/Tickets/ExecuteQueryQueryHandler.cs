using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class ExecuteQueryQueryHandler
{
    public static async Task<ExecuteQueryResult> Handle(
        ExecuteQueryQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var guard = SqlGuard.Inspect(query.Sql);
        if (!guard.Ok) {
            throw new InvalidOperationException($"SQL rejected by guard: {guard.Reason}");
        }
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var result = await client.CachedAsync(
            HaloPsaCacheTier.Sql, "sql", HaloPsaReadCache.NormalizeSql(query.Sql), [HaloPsaCacheTags.Sql],
            ct => client.ExecuteQueryAsync(query.Sql, ct), cancellationToken).ConfigureAwait(false);
        return new ExecuteQueryResult(result.Count, result.Rows, result.RawResponse);
    }
}