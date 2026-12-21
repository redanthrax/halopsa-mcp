using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

/// <summary>Catalog-backed search, describe, read and write over HaloPSA's REST API, under the write policy.</summary>
internal sealed class ApiRawAccess {
    internal const string SearchTool = "halopsa_api_search";
    internal const string DescribeTool = "halopsa_api_describe";
    internal const string GetTool = "halopsa_api_get";
    internal const string InvokeTool = "halopsa_api_invoke";
    internal const int MaxPageSize = 100;
    internal const int DefaultPageSize = 50;
    private const int TargetMaxChars = 20_000;
    private const int SummaryChars = 140;
    private const int MaxRecordIdChars = 64;

    private readonly ApiCatalogService _catalogs;
    private readonly ApiCachePolicy _cachePolicy;
    private readonly IReadOnlyList<string> _bodyFlags;
    private readonly IApiWriteConfirmer _confirmer;
    private readonly ILogger _logger;

    internal ApiRawAccess(
        ApiCatalogService catalogs, ApiCatalogOverlay overlay, ApiPolicy policy, IApiWriteConfirmer confirmer, ILogger<ApiRawAccess> logger) {
        ArgumentNullException.ThrowIfNull(overlay);
        _catalogs = catalogs;
        _cachePolicy = new ApiCachePolicy(overlay);
        _bodyFlags = overlay.SideEffectBodyFlags;
        Policy = policy;
        _confirmer = confirmer;
        _logger = logger;
    }

    public ApiPolicy Policy { get; }

    internal string Search(string query, string? area, string? method, string? tier) {
        if (string.IsNullOrWhiteSpace(query)) {
            throw new ToolInputException("query is required");
        }
        var catalog = RequireCatalog();
        var filter = new ApiSearchFilter {
            Area = string.IsNullOrWhiteSpace(area) ? null : ResolveArea(catalog, area.Trim()),
            Method = string.IsNullOrWhiteSpace(method) ? null : ParseMethod(method, "GET", "POST", "DELETE"),
            MaxTier = string.IsNullOrWhiteSpace(tier)
                ? null
                : ApiTiers.Parse(tier) ?? throw new ToolInputException($"tier must be one of: {ApiTiers.Names}")
        };
        var hits = catalog.Search(query, filter);
        var result = new JsonObject {
            ["query"] = query,
            ["hits"] = new JsonArray([.. hits.Select(h => (JsonNode)Hit(h.Operation))])
        };
        result[hits.Count == 0 ? "hint" : "next_step"] = hits.Count == 0
            ? "No matches. Try a resource name or alias; areas include " +
              string.Join(", ", catalog.Areas().Take(15).Select(a => a.Name)) + "."
            : $"Call {DescribeTool} with op set to a hit's op for its parameters and body fields.";
        return ApiOutputLimiter.Render(result, "hits");
    }

    internal string Describe(string op, string? fields) {
        if (string.IsNullOrWhiteSpace(op)) {
            throw new ToolInputException("op is required, e.g. \"GET /Tickets\"");
        }
        var catalog = RequireCatalog();
        var operation = Resolve(catalog, op.Trim());
        var description = catalog.Describe(operation.Id, fields)
            ?? throw new ToolInputException($"No operation '{op.Trim()}'. Use {SearchTool} to find one.");
        var decision = Decide(operation, operation.Tier);
        var result = new JsonObject { ["op"] = operation.Id };
        if (operation.Summary is { } summary) {
            result["summary"] = summary;
        }
        result["area"] = operation.Area;
        result["tier"] = ApiTiers.Name(operation.Tier);
        result["policy"] = decision.Summary;
        result["tool"] = operation.Method == "GET" ? GetTool : InvokeTool;
        if (operation.Note is { } note) {
            result["note"] = note;
        }
        if (operation.OffSpec) {
            result["off_spec"] = true;
        }
        if (operation.Paging != ApiPagingStyle.None) {
            result["paging"] = operation.Paging == ApiPagingStyle.Pageinate
                ? $"pageinate: {GetTool} sends pageinate=true with page_no and page_size (max {MaxPageSize}) when you pass page"
                : $"{operation.Paging.ToString().ToLowerInvariant()}: pass its paging parameters in query";
        }
        if (operation.WrapperKey is { } wrapper) {
            result["wrapper_key"] = wrapper;
        }
        result["parameters"] = new JsonArray([.. description.Parameters.Select(p => (JsonNode)Parameter(p))]);
        if (description.Parameters.Count < description.TotalParameterCount) {
            result["parameters_note"] = $"Showing {description.Parameters.Count} of {description.TotalParameterCount} parameters; pass fields=<substring> to filter.";
        }
        if (operation.Body.Kind != ApiBodyKind.None) {
            result["body"] = Body(operation, description, fields);
        }
        return ApiOutputLimiter.Render(result, "parameters");
    }

    internal async Task<string> GetAsync(
        HaloPsaClient client, string endpoint, JsonElement? query, int? page, int? pageSize, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(client);
        ApiEndpointGuard.ValidatePath(endpoint);
        var catalog = RequireCatalog();
        var path = endpoint.Split('?', 2)[0];
        var match = BestMatch(catalog, path, "GET") ?? throw NoMatch(catalog, path, "GET");
        var op = match.Operation;
        var decision = Decide(op, op.Tier);
        if (decision.Action != ApiPolicyAction.Allow) {
            _logger.ApiReadRejected(op.Id, ApiTiers.Name(op.Tier), decision.Reason, TraceId());
            throw new ToolInputException($"{op.Id} ({ApiTiers.Name(op.Tier)}) is not allowed: {decision.Reason}");
        }

        var parameters = Query(endpoint, query);
        ApplyPaging(op, parameters, page, pageSize);
        var data = _cachePolicy.Read(op, match) is { } caching
            ? await client.GetCachedAsync<JsonElement>(caching.Tier, path, parameters, caching.Tags, cancellationToken).ConfigureAwait(false)
            : await client.GetAsync<JsonElement>(path, parameters, cancellationToken).ConfigureAwait(false);

        var node = JsonSerializer.SerializeToNode(data);
        var redacted = ApiRedactor.Redact(node);
        var envelope = new JsonObject {
            ["operation"] = op.Id,
            ["tier"] = ApiTiers.Name(op.Tier)
        };
        if (redacted > 0) {
            envelope["redacted_fields"] = redacted;
        }
        envelope["data"] = node;
        return ApiOutputLimiter.Render(envelope, "data");
    }

    internal async Task<string> InvokeAsync(
        HaloPsaClient client, string endpoint, string method, JsonElement? body, bool? confirm, string? confirmationToken,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(client);
        var verb = ParseMethod(method, "POST", "DELETE");
        ApiEndpointGuard.ValidatePath(endpoint);
        ApiEndpointGuard.RejectReportWrite(endpoint, verb);
        var path = endpoint.Split('?', 2)[0];
        if (Policy.Options.ReadOnly) {
            Reject(verb + " " + LogValue.Path(path), "-", "-", "read-only");
            throw new ToolInputException($"The server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true): only GETs are allowed.");
        }
        var catalog = RequireCatalog();
        var match = BestMatch(catalog, path, verb) ?? throw NoMatch(catalog, path, verb);
        var op = match.Operation;

        JsonNode? validated;
        Dictionary<string, string> parameters;
        try {
            validated = ApiBodyValidator.Validate(op, catalog.Data, BodyNode(body));
            parameters = Query(endpoint, null);
        } catch (ToolInputException) {
            Reject(op.Id, ApiTiers.Name(op.Tier), RecordId(match, null), "invalid input");
            throw;
        }

        var why = new JsonArray($"catalog tier {ApiTiers.Name(op.Tier)}");
        var tier = op.Tier;
        if (tier == ApiRiskTier.Write && ApiBodyFlags.FindRaisingFlag(validated, _bodyFlags) is { } flag) {
            tier = ApiRiskTier.SideEffect;
            why.Add($"raised to side-effect: the body sets {flag}, which makes HaloPSA send something");
        }
        var tierName = ApiTiers.Name(tier);
        var record = RecordId(match, validated);
        var decision = Policy.Evaluate(op, tier);
        why.Add("policy: " + decision.Summary + (decision.Action == ApiPolicyAction.Deny ? "" : " (" + decision.Reason + ")"));
        if (decision.Action == ApiPolicyAction.Deny) {
            Reject(op.Id, tierName, record, decision.Reason);
            throw new ToolInputException($"{op.Id} ({tierName}) is not allowed: {decision.Reason}");
        }

        var request = verb + " " + endpoint;
        if (decision.Action == ApiPolicyAction.Confirm) {
            var binding = ApiConfirmationBinding.For(verb, endpoint, validated, client.SessionId);
            var outcome = await _confirmer.ConfirmAsync(new ApiPendingWrite(op, tier, binding, confirm, confirmationToken), cancellationToken)
                .ConfigureAwait(false);
            switch (outcome.State) {
                case ApiConfirmationState.Pending:
                    _logger.ApiWrite(op.Id, tierName, record, "confirmation_pending", TraceId());
                    return await DryRunAsync(client, catalog, op, request, tierName, why, record, path, validated, outcome, cancellationToken).ConfigureAwait(false);
                case ApiConfirmationState.Rejected:
                    Reject(op.Id, tierName, record, "confirmation rejected");
                    throw new ToolInputException(outcome.Reason ?? "confirmation rejected");
            }
        } else if (confirm == false) {
            _logger.ApiWrite(op.Id, tierName, record, "dry_run", TraceId());
            return await DryRunAsync(client, catalog, op, request, tierName, why, record, path, validated, null, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteAsync(client, match, tierName, record, verb, path, parameters, validated, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ExecuteAsync(
        HaloPsaClient client, ApiPathMatch match, string tierName, string record, string verb, string path,
        Dictionary<string, string> parameters, JsonNode? body, CancellationToken cancellationToken) {
        var op = match.Operation;
        JsonNode? result;
        try {
            if (verb == "DELETE") {
                await client.DeleteAsync(path, parameters, cancellationToken).ConfigureAwait(false);
                result = "deleted";
            } else {
                result = JsonSerializer.SerializeToNode(await client.PostAsync<JsonElement>(
                    path, (object?)body ?? new JsonObject(), parameters, cancellationToken).ConfigureAwait(false));
            }
        } catch (HaloPsaApiException ex) {
            _logger.ApiWrite(op.Id, tierName, record, ex.StatusCode is { } status ? "failed:" + (int)status : "failed", TraceId());
            throw;
        }
        await EvictAsync(client, match, body, cancellationToken).ConfigureAwait(false);
        if (record == "new" && SavedId(result) is { } saved) {
            record = saved;
        }
        _logger.ApiWrite(op.Id, tierName, record, "ok", TraceId());

        var redacted = ApiRedactor.Redact(result);
        var envelope = new JsonObject {
            ["executed"] = true,
            ["operation"] = op.Id,
            ["tier"] = tierName,
            ["record_id"] = record
        };
        if (redacted > 0) {
            envelope["redacted_fields"] = redacted;
        }
        envelope["result"] = result;
        return ApiOutputLimiter.Render(envelope, "result");
    }

    private async Task<string> DryRunAsync(
        HaloPsaClient client, ApiCatalog catalog, ApiOperation op, string request, string tierName, JsonArray why, string record, string path,
        JsonNode? body, ApiConfirmationOutcome? pending, CancellationToken cancellationToken) {
        var envelope = new JsonObject {
            ["dry_run"] = true,
            ["operation"] = op.Id,
            ["request"] = request,
            ["tier"] = tierName,
            ["why"] = why,
            ["record_id"] = record
        };
        if (op.Note is { } note) {
            envelope["note"] = note;
        }
        if (await TargetAsync(client, catalog, path, body, cancellationToken).ConfigureAwait(false) is { } target) {
            envelope["target"] = target;
        }
        var shownBody = body?.DeepClone();
        ApiRedactor.Redact(shownBody);
        envelope["body"] = shownBody;
        if (pending is { Token: { } token }) {
            envelope["confirmation_token"] = token;
            envelope["expires_at"] = pending.ExpiresAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            envelope["next_step"] = "Nothing was changed. Show this to the user; if they approve, repeat the same " + InvokeTool +
                " call (same endpoint, method and body) with confirm=true and this confirmation_token. The token works once, for this request and session only.";
        } else {
            envelope["next_step"] = $"Nothing was changed. Call {InvokeTool} again without confirm=false to execute.";
        }
        return ApiOutputLimiter.Render(envelope, "body");
    }

    private async Task<JsonObject?> TargetAsync(HaloPsaClient client, ApiCatalog catalog, string path, JsonNode? body, CancellationToken cancellationToken) {
        var candidates = new List<string>();
        if (SingleBodyId(body) is { } id) {
            candidates.Add(path.TrimEnd('/') + "/" + Uri.EscapeDataString(id));
        }
        var segments = path.TrimEnd('/').Split('/');
        candidates.AddRange(Enumerable.Range(0, Math.Max(0, segments.Length - 3)).Select(drop => string.Join('/', segments[..(segments.Length - drop)])));
        var target = candidates
            .Select(c => (Path: c, Match: catalog.Match(c, "GET").FirstOrDefault(m => m.PathValues.Count > 0)))
            .FirstOrDefault(c => c.Match is not null);
        if (target.Match is null) {
            return null;
        }
        var decision = Decide(target.Match.Operation, target.Match.Operation.Tier);
        if (decision.Action != ApiPolicyAction.Allow) {
            return new JsonObject { ["endpoint"] = target.Path, ["skipped"] = "reading it is " + decision.Summary };
        }
        try {
            var record = JsonSerializer.SerializeToNode(
                await client.GetAsync<JsonElement>(target.Path, TargetQuery(target.Match.Operation, body), cancellationToken).ConfigureAwait(false));
            ApiRedactor.Redact(record);
            var rendered = ApiOutputLimiter.Render(new JsonObject { ["endpoint"] = target.Path, ["record"] = record }, "record", TargetMaxChars);
            return JsonNode.Parse(rendered)!.AsObject();
        } catch (HaloPsaApiException ex) {
            return new JsonObject { ["endpoint"] = target.Path, ["error"] = ex.Message };
        }
    }

    private async Task EvictAsync(HaloPsaClient client, ApiPathMatch match, JsonNode? body, CancellationToken cancellationToken) {
        var eviction = _cachePolicy.Write(match.Operation, match, body);
        if (eviction.Tags is { } tags) {
            await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);
        } else {
            await client.InvalidateCacheAfterUntypedWriteAsync(cancellationToken).ConfigureAwait(false);
        }
        _logger.ApiCacheEvicted(match.Operation.Id, eviction.Scope,
            eviction.Resources.Count == 0 ? "-" : string.Join(',', eviction.Resources), TraceId());
    }

    private ApiCatalog RequireCatalog() {
        if (_catalogs.Catalog is { } catalog) {
            return catalog;
        }
        var status = _catalogs.Status;
        throw new ToolInputException(status.State switch {
            "disabled" => "The API catalog is turned off on this server (HALOPSA_API_CATALOG=off), so the raw API tools can't be used. Use the typed tools instead.",
            "loading" => "The API catalog is still loading from HaloPSA's OpenAPI spec. Try again in a few seconds.",
            _ => "The API catalog isn't available: it couldn't be loaded from HaloPSA's OpenAPI spec" +
                 (status.LastError is { } error ? " (" + error + ")" : "") + ". The server retries automatically; meanwhile use the typed tools."
        });
    }

    /// <summary>The policy decision as it applies to the tool that would run the operation; reads have no confirmation step.</summary>
    private ApiPolicyDecision Decide(ApiOperation op, ApiRiskTier tier) {
        var decision = Policy.Evaluate(op, tier);
        if (op.Method != "GET" || decision.Action != ApiPolicyAction.Confirm) {
            return decision;
        }
        return tier == ApiRiskTier.Blocked
            ? new ApiPolicyDecision(ApiPolicyAction.Allow, decision.Reason)
            : new ApiPolicyDecision(ApiPolicyAction.Deny, decision.Reason + ", and reads have no confirmation step");
    }

    private JsonObject Hit(ApiOperation op) {
        var summary = op.Summary ?? "";
        if (summary.Length > SummaryChars) {
            summary = summary[..SummaryChars].TrimEnd() + "…";
        }
        var hit = new JsonObject {
            ["op"] = op.Id,
            ["tier"] = ApiTiers.Name(op.Tier),
            ["summary"] = summary,
            ["policy"] = Decide(op, op.Tier).Summary,
            ["tool"] = op.Method == "GET" ? GetTool : InvokeTool
        };
        if (op.Note is { } note) {
            hit["note"] = note;
        }
        return hit;
    }

    private static JsonObject Parameter(ApiParameter p) {
        var node = new JsonObject { ["name"] = p.Name, ["in"] = p.In, ["type"] = p.Type };
        if (p.Required) {
            node["required"] = true;
        }
        if (!string.IsNullOrWhiteSpace(p.Description)) {
            node["description"] = p.Description;
        }
        return node;
    }

    private static JsonObject Body(ApiOperation op, ApiOperationDescription description, string? filter) {
        var body = new JsonObject {
            ["kind"] = op.Body.Kind switch {
                ApiBodyKind.ArrayOfObject => "array of objects (a single object is wrapped for you)",
                ApiBodyKind.Object => "object",
                _ => "not described by the spec"
            }
        };
        if (op.Body.Schema is { } schema && !schema.StartsWith("inline:", StringComparison.Ordinal)) {
            body["schema"] = schema;
        }
        var fields = new JsonObject();
        foreach (var field in description.Fields) {
            fields[field.Name] = field.Type;
        }
        body["fields"] = fields;
        var hasFilter = !string.IsNullOrWhiteSpace(filter);
        var available = hasFilter ? description.MatchingFieldCount : description.TotalFieldCount;
        if (hasFilter) {
            body["fields_note"] = $"{description.MatchingFieldCount} of {description.TotalFieldCount} fields contain '{filter!.Trim()}'" +
                (description.Fields.Count < available ? $"; showing {description.Fields.Count}." : ".");
        } else if (description.Fields.Count < available) {
            body["fields_note"] = $"Showing {description.Fields.Count} of {description.TotalFieldCount} fields, common fields first. Pass fields=<substring> to find others.";
        }
        if (description.SchemaTruncated) {
            body["schema_truncated"] = true;
        }
        return body;
    }

    private static ApiOperation Resolve(ApiCatalog catalog, string op) {
        var space = op.IndexOf(' ', StringComparison.Ordinal);
        var method = space < 0 ? null : op[..space].Trim().ToUpperInvariant();
        var path = space < 0 ? op : op[(space + 1)..].Trim();
        if (method is not null && catalog.Get(method + " " + path) is { } exact) {
            return exact;
        }
        var matches = catalog.Match(path, method).Select(m => m.Operation).ToList();
        if (method is not null && matches.Count > 0) {
            return matches[0];
        }
        if (matches.Count == 1) {
            return matches[0];
        }
        if (matches.Count > 1) {
            throw new ToolInputException($"'{op}' matches several operations: {string.Join(", ", matches.Select(m => m.Id))}. Pass one as \"METHOD /path\".");
        }
        var similar = catalog.Search(op, limit: 3).Select(h => h.Operation.Id).ToList();
        throw new ToolInputException($"No operation '{op}'." +
            (similar.Count > 0 ? $" Similar: {string.Join(", ", similar)}." : "") + $" Use {SearchTool} to find one.");
    }

    private static string ResolveArea(ApiCatalog catalog, string area) =>
        catalog.Areas().FirstOrDefault(a =>
            string.Equals(a.Name, area, StringComparison.OrdinalIgnoreCase) ||
            a.Aliases.Contains(area, StringComparer.OrdinalIgnoreCase))?.Name ?? area;

    private static string ParseMethod(string? method, params string[] allowed) {
        var verb = method?.Trim().ToUpperInvariant() ?? "";
        return allowed.Contains(verb, StringComparer.Ordinal)
            ? verb
            : throw new ToolInputException($"method must be {string.Join(" or ", allowed)}" +
                (verb == "PUT" ? " (HaloPSA's API has no PUT; updates are POSTs with the record's id)" : ""));
    }

    private static ApiPathMatch? BestMatch(ApiCatalog catalog, string path, string method) {
        var matches = catalog.Match(path, method);
        return matches.Count > 0 ? matches[0] : null;
    }

    private static ToolInputException NoMatch(ApiCatalog catalog, string path, string method) {
        var others = catalog.Match(path).Select(m => m.Operation.Id).Distinct(StringComparer.Ordinal).Take(5).ToList();
        return others.Count > 0
            ? new ToolInputException($"No {method} operation matches {path}. That path supports: {string.Join(", ", others)}.")
            : new ToolInputException($"No {method} operation matches {path} in the API catalog. Use {SearchTool} to find the right endpoint.");
    }

    private static void ApplyPaging(ApiOperation op, Dictionary<string, string> parameters, int? page, int? pageSize) {
        var wantsPage = page is not null || pageSize is not null;
        if (op.Paging != ApiPagingStyle.Pageinate) {
            if (wantsPage) {
                throw new ToolInputException(op.Paging == ApiPagingStyle.None
                    ? $"{op.Id} doesn't page"
                    : $"{op.Id} doesn't use pageinate paging; pass its paging parameters ({op.Paging.ToString().ToLowerInvariant()}) in query");
            }
            return;
        }
        if (wantsPage) {
            parameters["pageinate"] = "true";
            parameters["page_no"] = Math.Max(1, page ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            parameters["page_size"] = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
        } else if (parameters.TryGetValue("page_size", out var size) && int.TryParse(size, out var n) && n > MaxPageSize) {
            parameters["page_size"] = MaxPageSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static Dictionary<string, string> Query(string endpoint, JsonElement? query) {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = endpoint.Split('?', 2);
        if (parts.Length > 1) {
            AddQueryString(result, parts[1]);
        }
        if (query is { } q) {
            switch (q.ValueKind) {
                case JsonValueKind.Object:
                    foreach (var property in q.EnumerateObject()) {
                        result[property.Name] = Scalar(property.Value, property.Name);
                    }
                    break;
                case JsonValueKind.String when q.GetString()!.TrimStart().StartsWith('{'):
                    return Query(endpoint, ParseJson(q.GetString()!, "query"));
                case JsonValueKind.String:
                    AddQueryString(result, q.GetString()!.TrimStart('?'));
                    break;
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    break;
                default:
                    throw new ToolInputException("query must be a JSON object or a query string such as a=1&b=2");
            }
        }
        if (result.ContainsKey("tenant")) {
            throw new ToolInputException("tenant is set by the server and can't be passed in the query");
        }
        return result;
    }

    private static void AddQueryString(Dictionary<string, string> result, string query) {
        foreach (var (key, value) in QueryHelpers.ParseQuery(query)) {
            result[key] = value.ToString();
        }
    }

    private static string Scalar(JsonElement value, string name) => value.ValueKind switch {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => throw new ToolInputException($"query value '{name}' must be a string, number or boolean")
    };

    private static JsonNode? BodyNode(JsonElement? body) {
        if (body is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) {
            return null;
        }
        if (element.ValueKind == JsonValueKind.String) {
            var text = element.GetString()!;
            return string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.SerializeToNode(ParseJson(text, "body"));
        }
        return JsonSerializer.SerializeToNode(element);
    }

    private static JsonElement ParseJson(string text, string name) {
        try {
            return JsonElement.Parse(text);
        } catch (JsonException) {
            throw new ToolInputException($"{name} must be valid JSON");
        }
    }

    internal static IEnumerable<JsonObject> Items(JsonNode? body) => body switch {
        JsonObject single => [single],
        JsonArray array => array.OfType<JsonObject>(),
        _ => []
    };

    internal static string? IdText(JsonNode? value) {
        if (value is not JsonValue v || v.GetValueKind() is not (JsonValueKind.Number or JsonValueKind.String)) {
            return null;
        }
        var text = v.ToJsonString().Trim('"');
        var notPositive = long.TryParse(text, out var n) && n <= 0;
        return text.Length == 0 || notPositive ? null : text;
    }

    private static Dictionary<string, string>? TargetQuery(ApiOperation read, JsonNode? body) {
        if (Items(body).ToList() is not [var item]) {
            return null;
        }
        var query = read.Parameters
            .Where(p => p.In == "query" && p.Name.EndsWith("_id", StringComparison.OrdinalIgnoreCase))
            .Select(p => (p.Name, Value: IdText(item[p.Name])))
            .Where(p => p.Value is not null)
            .ToDictionary(p => p.Name, p => p.Value!, StringComparer.OrdinalIgnoreCase);
        return query.Count > 0 ? query : null;
    }

    private static string? SingleBodyId(JsonNode? body) {
        var items = Items(body).ToList();
        return items.Count == 1 ? IdText(items[0]["id"]) : null;
    }

    private static string RecordId(ApiPathMatch match, JsonNode? body) {
        if (match.PathValues.Count > 0) {
            return Clean(match.PathValues.TryGetValue("id", out var id) ? id : string.Join('&', match.PathValues.Values));
        }
        var ids = Items(body).Select(i => IdText(i["id"])).ToList();
        return ids.Count == 0 || ids.TrueForAll(i => i is null) ? "new" : Clean(string.Join(',', ids.Select(i => i ?? "new")));
    }

    private static string? SavedId(JsonNode? result) =>
        result switch {
            JsonObject obj => IdText(obj["id"]) is { } id ? Clean(id) : null,
            JsonArray array => array.OfType<JsonObject>().Select(o => IdText(o["id"])).OfType<string>().ToList() is { Count: > 0 } ids
                ? Clean(string.Join(',', ids))
                : null,
            _ => null
        };

    private static string Clean(string value) {
        var cleaned = new string([.. value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ',' or '&')]);
        return cleaned.Length > MaxRecordIdChars ? cleaned[..MaxRecordIdChars] + "…" : cleaned;
    }

    private void Reject(string operation, string tier, string record, string reason) =>
        _logger.ApiWriteRejected(operation, tier, record, reason, TraceId());

    private static string TraceId() => Activity.Current?.TraceId.ToString() ?? "none";
}
