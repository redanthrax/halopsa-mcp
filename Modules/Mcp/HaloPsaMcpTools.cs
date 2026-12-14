using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// MCP tools. Each tool builds a query or command, dispatches it through Wolverine's
/// <see cref="IMessageBus"/> to a handler in <c>Modules/HaloPsa/Handlers</c>, and renders the result.
/// </summary>
internal partial class HaloPsaMcpTools {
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

    private static async Task<string> InvokeAsync<TResult>(
        IMessageBus bus, AppConfig appConfig, object message, Func<TResult, Task<string>> render,
        CancellationToken cancellationToken)
        where TResult : class {
        try {
            var result = await bus.InvokeAsync<TResult>(message, cancellationToken).ConfigureAwait(false);
            return await render(result).ConfigureAwait(false);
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

    private static async Task<string> WithClient(
        HaloPsaClientFactory clientFactory, IHttpContextAccessor? httpContextAccessor, AppConfig appConfig,
        Func<HaloPsaClient, Task<string>> run, CancellationToken cancellationToken) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        return client is null ? HaloPsaMcpConstants.AuthRequiredMessage(appConfig) : await run(client).ConfigureAwait(false);
    }

    internal static string RenderRows(string key, PagedListResult page, string[]? fields, JsonObject? extra = null, ListExcerpt? excerpt = null) {
        var envelope = extra ?? [];
        envelope["count"] = page.Rows.Count;
        envelope["more_available"] = page.MoreAvailable;
        if (page.DroppedByRecheck > 0) {
            envelope["dropped_by_recheck"] = page.DroppedByRecheck;
            envelope["recheck_note"] = "HaloPSA returned rows that didn't match a filter; they were left out.";
        }
        if (page.Note is { } note) {
            envelope["note"] = note;
        }
        if (page.MoreAvailable) {
            envelope["hint"] = "More rows match: raise limit (up to 500) or narrow the filters.";
        }
        var rows = new JsonArray([.. page.Rows.Select(r => JsonSerializer.SerializeToNode(fields is null ? r : TrimFields(r, fields)))]);
        if (excerpt?.Apply(rows) is [_, ..] cut) {
            envelope["excerpt_note"] = $"{string.Join(", ", cut)} cut to {ListExcerpt.MaxChars} characters (ending in {ListExcerpt.Marker}); " +
                                       $"{excerpt.FullTextTool} returns the full text.";
        }
        envelope[key] = Trimmed(rows);
        return ApiOutputLimiter.Render(envelope, key);
    }

    internal static string RenderData(JsonElement data, string[]? fields = null, JsonObject? extra = null) {
        var envelope = extra ?? [];
        envelope["data"] = Trimmed(JsonSerializer.SerializeToNode(fields is null ? data : TrimFields(data, fields)));
        return ApiOutputLimiter.Render(envelope, "data");
    }

    private static JsonNode? Trimmed(JsonNode? node) {
        ApiRedactor.Redact(node);
        return node;
    }

    internal static string TrimmedJson(JsonElement payload, string[] collectionKeys, string[] fields) =>
        ToJson(TrimFields(UnwrapCollectionPayload(payload, collectionKeys), fields));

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

        // A HaloPSA entity response carrying an "id" (e.g. a ticket with a single "customfields" array)
        // is already the record itself — do not unwrap its only child array as if it were a collection wrapper.
        if (payload.TryGetProperty("id", out _)) {
            return payload;
        }

        JsonElement singleCollection = default;
        var collectionCount = 0;
        foreach (var value in payload.EnumerateObject()
                     .Select(p => p.Value)
                     .Where(v => v.ValueKind is JsonValueKind.Array or JsonValueKind.Object)) {
            collectionCount++;
            singleCollection = value;
            if (collectionCount > 1) {
                break;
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
                foreach (var prop in element.EnumerateObject().Where(p => allowed.Contains(p.Name))) {
                    prop.WriteTo(writer);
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
