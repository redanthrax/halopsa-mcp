#pragma warning disable IDE0005 // Using directives flagged as unnecessary but are required for the code
namespace HaloPsaMcp.Modules.Authentication.Endpoints;

/// <summary>
/// OAuth 2.1 PKCE authentication endpoints as minimal API
/// </summary>
internal static class OAuthEndpoints
{
    public static void MapOAuthEndpoints(this IEndpointRouteBuilder app, bool desktop)
    {
        // OAuth 2.1 discovery endpoints
        app.MapProtectedResourceMetadata();
        app.MapAuthorizationServerMetadata();
        app.MapMcpSchema();

        // OAuth 2.1 PKCE flow
        app.MapDynamicClientRegistration();
        app.MapAuthorize();
        app.MapCallback();
        app.MapTokenExchange();

        // Direct browser login (bypasses MCP client PKCE)
        if (desktop) {
            app.MapDirectLogin();
        } else {
            app.MapGet("/login", LoginPages.Reconnect);
        }
    }
}
