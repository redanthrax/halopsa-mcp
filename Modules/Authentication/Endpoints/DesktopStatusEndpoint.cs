using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

internal static class DesktopStatusEndpoint {
    public static void MapDesktopStatus(this IEndpointRouteBuilder app) {
        app.MapGet("/", DesktopStatus);
    }

    private static async Task<IResult> DesktopStatus(HttpContext context, AppConfig config, ITokenStore tokenStore, CancellationToken cancellationToken) {
        var loginUrl = HaloPsaMcpConstants.GetLoginUrl(config);
        var authenticated = await tokenStore.HasValidTokensAsync(cancellationToken).ConfigureAwait(false);
        return LoginPages.DesktopStatus(context, config, authenticated, loginUrl);
    }
}
