using System.Globalization;
using System.Net;
using System.Text;
using HaloPsaMcp.Modules.Common.Pages;
using HaloPsaMcp.Modules.Mcp;
using ModelContextProtocol.Authentication;

namespace HaloPsaMcp.Modules.Channel;

/// <summary>Takes the HTTP server's existing OAuth redirect on loopback, so no inbound connectivity or new server endpoint is needed.</summary>
internal sealed class ChannelSignIn(ChannelOptions options, IChannelSink sink, ILogger<ChannelSignIn> logger) {
    internal static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan AssetTimeout = TimeSpan.FromSeconds(2);

    private static readonly string DonePage = WebPage.Render(
        "Signed in to HaloPSA", "<p>The HaloPSA channel is signed in. You can close this tab.</p>");

    private static readonly string FailedPage = WebPage.Render(
        "Sign-in didn't complete", "<p>Restart the Claude Code session to try again.</p>");

    private int _attempts;

    internal async Task<AuthorizationResult?> AuthorizeAsync(AuthorizationCallbackContext context, CancellationToken cancellationToken) {
        using var listener = new HttpListener();
        listener.Prefixes.Add(options.CallbackOnAllInterfaces
            ? $"http://+:{options.CallbackPort.ToString(CultureInfo.InvariantCulture)}/"
            : new Uri(options.RedirectUri, "/").AbsoluteUri);
        try {
            listener.Start();
        } catch (HttpListenerException ex) {
            throw new ChannelSourceException(
                $"can't listen on {options.RedirectUri} for the sign-in redirect; free the port or set {ChannelOptions.CallbackPortEnv}", ex);
        }

        logger.ChannelSignInNeeded(context.AuthorizationUri);
        if (Interlocked.Increment(ref _attempts) == 1 && options.OpenBrowser) {
            BrowserLauncher.TryOpen(context.AuthorizationUri.AbsoluteUri, logger);
        }
        await sink.SendAsync(SignInNotice(context.AuthorizationUri), cancellationToken).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        while (true) {
            HttpListenerContext request;
            try {
                request = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
            } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
                throw new ChannelSourceException($"sign-in wasn't completed within {Timeout.TotalMinutes} minutes", ex);
            }
            if (request.Request.Url?.AbsolutePath != options.RedirectUri.AbsolutePath) {
                await RespondWithAssetAsync(request).ConfigureAwait(false);
                continue;
            }
            var query = request.Request.QueryString;
            var code = query["code"];
            await RespondAsync(request.Response, string.IsNullOrEmpty(code) ? FailedPage : DonePage).ConfigureAwait(false);
            await ServeAssetsAsync(listener, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(code)) {
                throw new ChannelSourceException("sign-in was refused or cancelled");
            }
            return new AuthorizationResult { Code = code, State = query["state"], Iss = query["iss"] };
        }
    }

    internal ChannelNotification SignInNotice(Uri authorizationUri) => new(
        $"The HaloPSA channel must sign in to {options.ServerUrl.GetLeftPart(UriPartial.Authority)} before it can deliver events. " +
        (options.OpenBrowser ? "A browser window should have opened; if it didn't, the user can open this link: " : "The user can sign in at: ") +
        authorizationUri.AbsoluteUri,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = "status" });

    // The browser asks for the page's stylesheet and fonts after the redirect, and the listener is closed once this returns.
    private static async Task ServeAssetsAsync(HttpListener listener, CancellationToken cancellationToken) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AssetTimeout);
        try {
            for (var served = 0; served < PageAssets.Count;) {
                var request = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
                if (await RespondWithAssetAsync(request).ConfigureAwait(false)) {
                    served++;
                }
            }
        } catch (Exception ex) when (ex is HttpListenerException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)) {
            return;
        }
    }

    private static async Task<bool> RespondWithAssetAsync(HttpListenerContext request) {
        if (PageAssets.Find(request.Request.Url?.AbsolutePath) is not { } asset) {
            request.Response.StatusCode = (int)HttpStatusCode.NotFound;
            request.Response.Close();
            return false;
        }
        await RespondAsync(request.Response, asset.ContentType, asset.Content).ConfigureAwait(false);
        return true;
    }

    private static Task RespondAsync(HttpListenerResponse response, string html) {
        response.Headers["Content-Security-Policy"] = WebPage.ContentSecurityPolicy;
        return RespondAsync(response, WebPage.ContentType, Encoding.UTF8.GetBytes(html));
    }

    private static async Task RespondAsync(HttpListenerResponse response, string contentType, byte[] body) {
        response.ContentType = contentType;
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
        response.Close();
    }
}
