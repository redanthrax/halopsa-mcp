using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

internal sealed record AttachmentOptions(IReadOnlyList<string> HostPatterns, long MaxBytes) {
    internal const string HostsEnv = "HALOPSA_ATTACHMENT_HOSTS";
    internal const string MaxBytesEnv = "HALOPSA_ATTACHMENT_MAX_BYTES";

    /// <summary>HaloPSA serves attachment downloads from its CDN under this domain.</summary>
    internal static readonly string[] DefaultHostPatterns = ["*.haloservicedesk.com"];

    internal static AttachmentOptions Default { get; } = new(DefaultHostPatterns, AttachmentData.DefaultMaxBytes);

    internal static AttachmentOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        var hosts = (configuration[HostsEnv] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.ToLowerInvariant())
            .ToList();
        var invalid = hosts.FirstOrDefault(h => !IsValidPattern(h));
        if (invalid is not null) {
            throw new InvalidOperationException(
                $"{HostsEnv}: '{invalid}' isn't a host name or a *.domain pattern (no scheme, port or path).");
        }
        var maxText = configuration[MaxBytesEnv];
        var max = AttachmentData.DefaultMaxBytes;
        if (!string.IsNullOrWhiteSpace(maxText) &&
            (!long.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out max) || max < 1)) {
            throw new InvalidOperationException($"{MaxBytesEnv} must be a positive number of bytes.");
        }
        return new AttachmentOptions(hosts.Count > 0 ? hosts : DefaultHostPatterns, max);
    }

    private static bool IsValidPattern(string pattern) {
        var host = pattern.StartsWith("*.", StringComparison.Ordinal) ? pattern[2..] : pattern;
        return host.Contains('.', StringComparison.Ordinal)
            && Uri.CheckHostName(host) == UriHostNameType.Dns
            && !host.Contains('*', StringComparison.Ordinal);
    }
}

internal sealed record DownloadedFile(byte[] Content, string? ContentType, string? FileName = null);

/// <summary>
/// Fetches the short-lived file links HaloPSA hands out for attachments. Sends no credentials and follows no
/// redirects, and only fetches HTTPS URLs on the HaloPSA host or an allowed host, so a link in a HaloPSA
/// response can't make this server call an internal or arbitrary address.
/// </summary>
internal sealed class AttachmentDownloader(IHttpClientFactory httpClientFactory, AttachmentOptions options) {
    internal const string HttpClientName = "halopsa-files";

    public AttachmentOptions Options => options;

    internal bool IsAllowed(Uri uri, string haloUrl) {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) {
            return false;
        }
        var host = uri.IdnHost.ToLowerInvariant();
        var haloHost = Uri.TryCreate(haloUrl, UriKind.Absolute, out var halo) ? halo.IdnHost.ToLowerInvariant() : null;
        return host == haloHost || options.HostPatterns.Any(p => Matches(host, p));
    }

    internal async Task<DownloadedFile> DownloadAsync(string? link, string haloUrl, CancellationToken cancellationToken) {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)) {
            throw new ToolInputException("HaloPSA returned no download link for this attachment.");
        }
        if (!IsAllowed(uri, haloUrl)) {
            throw new ToolInputException(
                $"HaloPSA's download link isn't on an allowed host (HTTPS on the HaloPSA host or {AttachmentOptions.HostsEnv}: " +
                $"{string.Join(", ", options.HostPatterns)}), so it wasn't fetched.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400) {
            throw new ToolInputException("The attachment download redirected elsewhere, which this server doesn't follow.");
        }
        if (!response.IsSuccessStatusCode) {
            throw new HaloPsaApiException($"Attachment download failed ({status}).", response.StatusCode);
        }
        if (response.Content.Headers.ContentLength is { } length && length > options.MaxBytes) {
            throw TooLarge(length);
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false)) {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0) {
                if (buffer.Length + read > options.MaxBytes) {
                    throw TooLarge(null);
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            var disposition = response.Content.Headers.ContentDisposition;
            return new DownloadedFile(buffer.ToArray(), response.Content.Headers.ContentType?.MediaType,
                (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"'));
        }
    }

    private ToolInputException TooLarge(long? length) =>
        new($"The attachment is larger than {AttachmentOptions.MaxBytesEnv} ({options.MaxBytes} bytes)" +
            (length is { } n ? $": {n} bytes." : "."));

    private static bool Matches(string host, string pattern) =>
        pattern.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(pattern[1..], StringComparison.Ordinal) && host.Length > pattern.Length - 1
            : host == pattern;

    internal static HttpMessageHandler CreateHandler() =>
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All };
}
