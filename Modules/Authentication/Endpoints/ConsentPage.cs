using System.Net;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

internal static class ConsentPage {
    internal static IResult Ask(HttpContext context, string? clientName, string redirectUri, string haloPsaUrl, string request) {
        var redirect = new Uri(redirectUri);
        var destination = redirect.IsLoopback
            ? $"an app on this computer (<strong>{Encode(redirect.Authority)}</strong>)"
            : $"<strong>{Encode(redirect.Authority)}</strong>";
        var name = string.IsNullOrEmpty(clientName)
            ? "The app didn't give a name."
            : $"The app calls itself \"{Encode(clientName)}\". This name isn't verified.";
        return Page(context, StatusCodes.Status200OK, "Connect an app to HaloPSA?", $"""
            <p>Access will be given to {destination}.</p>
            <p class="muted">{name}</p>
            <p>It will be able to read and change what you can in <strong>{Encode(new Uri(haloPsaUrl).Host)}</strong>.</p>
            <p class="warn">Continue only if you just started connecting this app yourself. If someone sent you this link, cancel.</p>
            <form method="post" action="/authorize">
              <input type="hidden" name="request" value="{Encode(request)}" />
              <button class="btn" name="decision" value="continue">Continue to HaloPSA</button>
              <button class="btn plain" name="decision" value="cancel">Cancel</button>
            </form>
            """);
    }

    internal static IResult Failed(HttpContext context) =>
        Page(context, StatusCodes.Status400BadRequest, "This sign-in can't continue", """
            <p>It expired, was already used, or was started in another browser. Connect again from your app, and finish in the same browser with cookies allowed.</p>
            """);

    private static IResult Page(HttpContext context, int status, string title, string body) {
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'";
        return Results.Content($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{title}}</title>
              <style>
                body { font-family: system-ui, sans-serif; max-width: 34rem; margin: 3rem auto; padding: 0 1rem; color: #1a1a1a; line-height: 1.5; overflow-wrap: anywhere; }
                h1 { font-size: 1.35rem; }
                .btn { padding: 0.6rem 1rem; margin: 0.5rem 0.5rem 0 0; font: inherit; background: #2563eb; color: #fff; border: 1px solid #2563eb; border-radius: 6px; cursor: pointer; }
                .plain { background: #fff; color: #1a1a1a; border-color: #767676; }
                .muted { color: #555; font-size: 0.9rem; }
                .warn { color: #9a3412; }
              </style>
            </head>
            <body>
            <h1>{{title}}</h1>
            {{body}}
            </body>
            </html>
            """, "text/html; charset=utf-8", statusCode: status);
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
