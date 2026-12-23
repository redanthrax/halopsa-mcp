using HaloPsaMcp.Modules.Common.Pages;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

internal static class ConsentPage {
    internal static IResult Ask(HttpContext context, string? clientName, string redirectUri, string haloPsaUrl, string request) {
        var redirect = new Uri(redirectUri);
        var host = $"<code>{WebPage.Encode(redirect.Authority)}</code>";
        var destination = redirect.IsLoopback ? $"an app on this computer ({host})" : host;
        var name = string.IsNullOrEmpty(clientName)
            ? "The app didn't give a name."
            : $"The app calls itself \"{WebPage.Encode(clientName)}\". This name isn't verified.";
        return WebPage.Result(context, "Connect an app to HaloPSA?", $"""
            <p>Access will be given to {destination}.</p>
            <p class="muted">{name}</p>
            <p>It will be able to read and change what you can in <code>{WebPage.Encode(new Uri(haloPsaUrl).Host)}</code>.</p>
            <p class="warning">Continue only if you just started connecting this app yourself. If someone sent you this link, cancel.</p>
            <form class="actions" method="post" action="authorize">
              <input type="hidden" name="request" value="{WebPage.Encode(request)}">
              <button class="button" name="decision" value="continue">Continue to HaloPSA</button>
              <button class="button secondary" name="decision" value="cancel">Cancel</button>
            </form>
            """);
    }

    internal static IResult Failed(HttpContext context) =>
        WebPage.Result(context, "This sign-in can't continue", """
            <p>It expired, was already used, or was started in another browser. Connect again from your app, and finish in the same browser with cookies allowed.</p>
            """, StatusCodes.Status400BadRequest);
}
