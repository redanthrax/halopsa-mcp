namespace HaloPsaMcp.Modules.Common.Security;

/// <summary>Stops the sign-in pages being framed and keeps tokens out of caches.</summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next) {
    private static readonly string[] NoStorePaths = ["/login", "/success", "/authorize", "/callback", "/token", "/register"];

    public Task InvokeAsync(HttpContext context) {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        if (NoStorePaths.Any(p => context.Request.Path.StartsWithSegments(p))) {
            headers.CacheControl = "no-store";
            headers.Pragma = "no-cache";
        }
        return next(context);
    }
}
