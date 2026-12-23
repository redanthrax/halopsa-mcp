using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Pages;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

internal static class LoginPages {
    internal static IResult Success(HttpContext context) => WebPage.Result(context, "Signed in to HaloPSA", """
        <p><span class="chip success">Signed in</span></p>
        <p>You can close this tab and return to your MCP client. Retry your request; there's no need to restart.</p>
        """);

    internal static IResult Reconnect(HttpContext context) => WebPage.Result(context, "Sign in from your MCP client", """
        <p>To sign in again, disconnect and reconnect the HaloPSA connector in your MCP client.</p>
        """);

    internal static IResult Failed(HttpContext context, string message, int status) =>
        WebPage.Result(context, "Sign-in didn't complete", $"""<p>{WebPage.Encode(message)}</p>""", status);

    internal static IResult DesktopStatus(HttpContext context, AppConfig config, bool authenticated, string loginUrl) {
        var url = WebPage.Encode(loginUrl);
        var status = authenticated
            ? """
              <p><span class="chip success">Signed in</span></p>
              <p>Return to your MCP client and retry your request.</p>
              """
            : $"""
              <p>Not signed in yet.</p>
              <p class="actions"><a class="button" href="{url}">Sign in to HaloPSA</a></p>
              """;
        return WebPage.Result(context, "HaloPSA sign-in", $"""
            <p class="muted">HaloPSA: <code>{WebPage.Encode(config.HaloPsa.Url)}</code></p>
            {status}
            <p class="muted">Sign-in address: <code>{url}</code></p>
            """);
    }
}
