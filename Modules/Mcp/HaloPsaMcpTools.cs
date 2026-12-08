using System.Globalization;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// MCP tools. Each tool builds a query or command, dispatches it through Wolverine's
/// <see cref="IMessageBus"/> to a handler in <c>Modules/HaloPsa/Handlers</c>, and renders the result.
/// </summary>
internal partial class HaloPsaMcpTools {
    private const double ListSizeWarningKb = 100;

    private static readonly JsonSerializerOptions IndentedJsonOptions = HaloPsaMcpConstants.IndentedJsonOptions;

    private static async Task<string> Invoke<TResult>(
        IMessageBus bus, AppConfig appConfig, object message, Func<TResult, string> render,
        CancellationToken cancellationToken)
        where TResult : class {
        try {
            var result = await bus.InvokeAsync<TResult>(message, cancellationToken).ConfigureAwait(false);
            return render(result);
        } catch (UnauthorizedAccessException) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
    }

    private static Task<string> InvokeJson<TQuery, TResult>(
        IMessageBus bus, AppConfig appConfig, TQuery query, Func<TResult, JsonElement> select,
        CancellationToken cancellationToken)
        where TQuery : class
        where TResult : class =>
        Invoke<TResult>(bus, appConfig, query, r => ToJson(select(r)), cancellationToken);

    private static string ToJson(object value) => JsonSerializer.Serialize(value, IndentedJsonOptions);

    internal static string TrimmedJson(JsonElement payload, string[] collectionKeys, string[] fields) =>
        ToJson(TrimFields(UnwrapCollectionPayload(payload, collectionKeys), fields));

    internal static string WithSizeWarning(string json, CompositeFormat warning, double thresholdKb = ListSizeWarningKb) {
        var sizeKb = Encoding.UTF8.GetByteCount(json) / 1024.0;
        return sizeKb > thresholdKb
            ? json + "\n\n" + string.Format(CultureInfo.InvariantCulture, warning, sizeKb)
            : json;
    }

    private static HttpContext? GetContext(IHttpContextAccessor? accessor) => accessor?.HttpContext;

    internal static JsonElement TrimFields(JsonElement element, string[] allowedFields) {
        var allowed = new HashSet<string>(allowedFields, StringComparer.OrdinalIgnoreCase);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) {
            WriteTrimmed(writer, element, allowed);
        }
        return JsonSerializer.Deserialize<JsonElement>(stream.ToArray());
    }

    internal static JsonElement UnwrapCollectionPayload(JsonElement payload, params string[] preferredKeys) {
        if (payload.ValueKind != JsonValueKind.Object) {
            return payload;
        }

        foreach (var key in preferredKeys) {
            if (payload.TryGetProperty(key, out var candidate) &&
                (candidate.ValueKind == JsonValueKind.Array || candidate.ValueKind == JsonValueKind.Object)) {
                return candidate;
            }
        }

        JsonElement singleCollection = default;
        var collectionCount = 0;
        foreach (var prop in payload.EnumerateObject()) {
            if (prop.Value.ValueKind == JsonValueKind.Array || prop.Value.ValueKind == JsonValueKind.Object) {
                collectionCount++;
                singleCollection = prop.Value;
                if (collectionCount > 1) {
                    break;
                }
            }
        }

        return collectionCount == 1 ? singleCollection : payload;
    }

    private static void WriteTrimmed(Utf8JsonWriter writer, JsonElement element, HashSet<string> allowed) {
        switch (element.ValueKind) {
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) {
                    WriteTrimmed(writer, item, allowed);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject()) {
                    if (allowed.Contains(prop.Name)) {
                        prop.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static JsonElement? FirstObject(JsonElement result) {
        if (result.ValueKind == JsonValueKind.Array && result.GetArrayLength() > 0) {
            return result[0];
        }
        if (result.ValueKind == JsonValueKind.Object) {
            return result;
        }
        return null;
    }
}
