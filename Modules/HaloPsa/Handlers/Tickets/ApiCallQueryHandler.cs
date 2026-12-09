using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class ApiCallQueryHandler
{
    public static async Task<ApiCallResult> Handle(
        ApiCallQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        ApiEndpointGuard.Validate(query.Endpoint, query.Method, query.Body);

        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        object? bodyObj = null;
        if (!string.IsNullOrEmpty(query.Body))
        {
            bodyObj = JsonSerializer.Deserialize<object>(query.Body);
        }

        var result = await client.MakeApiCallAsync(query.Endpoint, query.Method, bodyObj, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!string.Equals(query.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await client.InvalidateCacheAfterUntypedWriteAsync(cancellationToken).ConfigureAwait(false);
        }
        return new ApiCallResult(result);
    }
}