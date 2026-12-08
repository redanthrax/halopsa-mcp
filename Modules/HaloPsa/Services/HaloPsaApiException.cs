using System.Net;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>
/// A failed HaloPSA call. The message carries only the operation and status code, never the
/// response body, so it is safe to show to MCP clients.
/// </summary>
internal sealed class HaloPsaApiException : HttpRequestException {
    public HaloPsaApiException() { }

    public HaloPsaApiException(string message) : base(message) { }

    public HaloPsaApiException(string message, Exception innerException) : base(message, innerException) { }

    public HaloPsaApiException(string message, HttpStatusCode statusCode) : base(message, inner: null, statusCode) { }
}
