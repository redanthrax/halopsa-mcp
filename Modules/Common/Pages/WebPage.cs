using System.Net;

namespace HaloPsaMcp.Modules.Common.Pages;

/// <summary>The shell every HTML page shares.</summary>
internal static class WebPage {
    internal const string ContentType = "text/html; charset=utf-8";

    internal const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; font-src 'self'; img-src 'self'; base-uri 'none'; frame-ancestors 'none'";

    internal static IResult Result(HttpContext context, string title, string body, int status = StatusCodes.Status200OK) {
        context.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        return Results.Content(Render(title, body), ContentType, statusCode: status);
    }

    /// <param name="title">Plain text.</param>
    /// <param name="body">HTML; anything not written here must go through <see cref="Encode"/> first.</param>
    internal static string Render(string title, string body) => $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <link rel="icon" type="image/svg+xml" href="assets/favicon.svg">
          <link rel="stylesheet" href="assets/pages.css">
          <title>{Encode(title)}</title>
        </head>
        <body>
          <div class="frame">
            <p class="brand"><span>&gt;_</span> halopsa mcp</p>
            <main>
              <h1>{Encode(title)}</h1>
              {body}
            </main>
          </div>
        </body>
        </html>
        """;

    internal static string Encode(string value) => WebUtility.HtmlEncode(value);
}
