using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

/// <summary>Builds an <see cref="ApiCatalogData"/> from an OpenAPI 3 document and the overlay.</summary>
internal sealed partial class ApiCatalogBuilder {
    internal const int MaxSchemaDepth = 2;
    internal const int MaxSchemaFields = 2000;

    private static readonly string[] Methods = ["get", "post", "put", "patch", "delete"];

    private readonly ApiCatalogOverlay _overlay;
    private readonly ApiRiskClassifier _classifier;
    private readonly string[] _scrubbed;
    private readonly int _maxFields;
    private JsonElement _schemas;
    private JsonElement _parameters;
    private readonly Dictionary<string, ApiSchemaFields> _flattened = new(StringComparer.Ordinal);

    /// <param name="overlay">Overlay to merge.</param>
    /// <param name="instanceUrl">Removed from every copied string so the catalog never names the instance.</param>
    /// <param name="maxFields">Per-schema cap on nested fields; top-level properties are always kept.</param>
    internal ApiCatalogBuilder(ApiCatalogOverlay overlay, string? instanceUrl, int maxFields = MaxSchemaFields) {
        _overlay = overlay;
        _maxFields = maxFields;
        _classifier = new ApiRiskClassifier(overlay);
        _scrubbed = ScrubTargets(instanceUrl);
    }

    internal static string Hash(ReadOnlySpan<byte> spec) => Convert.ToHexStringLower(SHA256.HashData(spec));

    internal ApiCatalogData Build(ReadOnlyMemory<byte> spec, DateTimeOffset builtAt) {
        using var doc = JsonDocument.Parse(spec, new JsonDocumentOptions { MaxDepth = 256 });
        return Build(doc.RootElement, Hash(spec.Span), builtAt);
    }

    private ApiCatalogData Build(JsonElement root, string specHash, DateTimeOffset builtAt) {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("paths", out var paths) ||
            paths.ValueKind != JsonValueKind.Object) {
            throw new JsonException("Not an OpenAPI document: no paths object.");
        }
        if (root.TryGetProperty("components", out var components)) {
            components.TryGetProperty("schemas", out _schemas);
            components.TryGetProperty("parameters", out _parameters);
        }

        var raw = new List<RawOperation>();
        foreach (var pathItem in paths.EnumerateObject()) {
            if (pathItem.Value.ValueKind != JsonValueKind.Object) {
                continue;
            }
            var path = NormalizePath(pathItem.Name);
            pathItem.Value.TryGetProperty("parameters", out var shared);
            foreach (var (method, op) in Methods
                         .Select(m => (Method: m, Found: pathItem.Value.TryGetProperty(m, out var o), Op: o))
                         .Where(x => x.Found && x.Op.ValueKind == JsonValueKind.Object)
                         .Select(x => (x.Method, x.Op))) {
                raw.Add(ReadOperation(method.ToUpperInvariant(), path, op, shared));
            }
        }

        var areaOfTag = ResolveTagAreas(raw);
        var operations = new List<ApiOperation>(raw.Count + _overlay.OffSpec.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw) {
            var area = r.Tag is not null && areaOfTag.TryGetValue(r.Tag, out var a) ? a : FirstSegment(r.Path);
            var id = OpId(r.Method, r.Path);
            if (!seen.Add(id)) {
                continue;
            }
            var parameters = MergeOverlayParameters(id, r.Parameters);
            _overlay.WrapperKeys.TryGetValue(id, out var overlayWrapper);
            operations.Add(new ApiOperation {
                Id = id,
                Method = r.Method,
                Path = r.Path,
                Area = area,
                Tag = r.Tag,
                Summary = r.Summary,
                Parameters = parameters,
                Body = r.Body,
                Paging = PagingOf(parameters),
                WrapperKey = overlayWrapper ?? r.WrapperKey,
                Tier = _classifier.Classify(r.Method, r.Path, area),
                Note = BlockNote(r.Method, r.Path)
            });
        }
        foreach (var extra in _overlay.OffSpec) {
            var method = extra.Method.ToUpperInvariant();
            var path = NormalizePath(extra.Path);
            var id = OpId(method, path);
            if (!seen.Add(id)) {
                continue;
            }
            var area = string.IsNullOrWhiteSpace(extra.Area) ? FirstSegment(path) : extra.Area;
            var parameters = MergeOverlayParameters(id, [.. extra.Parameters.Select(ToParameter)]);
            operations.Add(new ApiOperation {
                Id = id,
                Method = method,
                Path = path,
                Area = area,
                Summary = extra.Summary,
                Parameters = parameters,
                Body = new ApiBody { Kind = extra.Body },
                Paging = PagingOf(parameters),
                WrapperKey = extra.WrapperKey,
                Tier = _classifier.Classify(method, path, area),
                OffSpec = true,
                Note = extra.Note ?? BlockNote(method, path)
            });
        }

        return new ApiCatalogData {
            SpecHash = specHash,
            OverlayHash = _overlay.Hash,
            ApiVersion = ReadVersion(root),
            BuiltAt = builtAt,
            Operations = operations,
            Schemas = new Dictionary<string, ApiSchemaFields>(_flattened, StringComparer.Ordinal),
            Areas = BuildAreas(operations)
        };
    }

    internal static string OpId(string method, string path) => method.ToUpperInvariant() + " " + path;

    internal static string NormalizePath(string path) {
        var p = path.Trim();
        if (!p.StartsWith('/')) {
            p = "/" + p;
        }
        if (p.Equals("/api", StringComparison.OrdinalIgnoreCase)) {
            return "/";
        }
        if (p.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
            p = p[4..];
        }
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    internal static string FirstSegment(string path) {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? "Other" : segments[0];
    }

    private string? BlockNote(string method, string path) {
        var reason = _classifier.BlockReason(method, path);
        return reason is null ? null : "Blocked: " + reason;
    }

    private RawOperation ReadOperation(string method, string path, JsonElement op, JsonElement shared) {
        string? tag = null;
        if (op.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array) {
            foreach (var t in tags.EnumerateArray()) {
                if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString())) {
                    tag = t.GetString();
                    break;
                }
            }
        }

        var parameters = new List<ApiParameter>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[] { op, shared }) {
            var list = source.ValueKind == JsonValueKind.Object && source.TryGetProperty("parameters", out var p) ? p : source;
            if (list.ValueKind != JsonValueKind.Array) {
                continue;
            }
            parameters.AddRange(list.EnumerateArray()
                .Select(ReadParameter)
                .OfType<ApiParameter>()
                .Where(p => names.Add(p.In + ":" + p.Name)));
        }

        return new RawOperation(method, path, tag, Clean(Str(op, "summary")), parameters, ReadBody(method, path, op),
            ReadWrapperKey(op));
    }

    private ApiParameter? ReadParameter(JsonElement item) {
        if (Resolve(item, _parameters, out _) is not { ValueKind: JsonValueKind.Object } p) {
            return null;
        }
        var name = Str(p, "name");
        var location = Str(p, "in");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(location)) {
            return null;
        }
        var type = p.TryGetProperty("schema", out var schema) ? TypeOf(schema) : "string";
        return new ApiParameter {
            Name = name,
            In = location,
            Type = type,
            Required = location == "path" || (p.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.True),
            Description = Clean(Str(p, "description"))
        };
    }

    private ApiBody ReadBody(string method, string path, JsonElement op) {
        if (!op.TryGetProperty("requestBody", out var body) ||
            Resolve(body, default, out _) is not { ValueKind: JsonValueKind.Object } resolved ||
            !resolved.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object) {
            return ApiBody.None;
        }
        JsonElement? media = null;
        foreach (var entry in content.EnumerateObject()) {
            if (entry.Name.Equals("application/json", StringComparison.OrdinalIgnoreCase)) {
                media = entry.Value;
                break;
            }
            media ??= entry.Value;
        }
        if (media is not { } m || !m.TryGetProperty("schema", out var schema)) {
            return new ApiBody { Kind = ApiBodyKind.Other };
        }

        var inlineName = "inline:" + OpId(method, path);
        if (Str(schema, "type") == "array") {
            if (schema.TryGetProperty("items", out var items) && IsObjectSchema(items)) {
                return new ApiBody { Kind = ApiBodyKind.ArrayOfObject, Schema = Flatten(items, inlineName) };
            }
            return new ApiBody { Kind = ApiBodyKind.Other };
        }
        return IsObjectSchema(schema)
            ? new ApiBody { Kind = ApiBodyKind.Object, Schema = Flatten(schema, inlineName) }
            : new ApiBody { Kind = ApiBodyKind.Other };
    }

    private bool IsObjectSchema(JsonElement schema) {
        var resolved = Resolve(schema, _schemas, out _);
        return resolved is { ValueKind: JsonValueKind.Object } r &&
            (Str(r, "type") == "object" || r.TryGetProperty("properties", out _));
    }

    private string? ReadWrapperKey(JsonElement op) {
        if (!op.TryGetProperty("responses", out var responses) || responses.ValueKind != JsonValueKind.Object) {
            return null;
        }
        foreach (var code in new[] { "200", "201" }) {
            if (!responses.TryGetProperty(code, out var response) ||
                !response.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object) {
                continue;
            }
            foreach (var media in content.EnumerateObject()) {
                if (!media.Value.TryGetProperty("schema", out var schema) ||
                    Resolve(schema, _schemas, out _) is not { ValueKind: JsonValueKind.Object } resolved ||
                    !resolved.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object ||
                    !props.TryGetProperty("record_count", out _)) {
                    continue;
                }
                foreach (var prop in props.EnumerateObject()) {
                    if (Str(prop.Value, "type") == "array" && prop.Value.TryGetProperty("items", out var items) &&
                        items.TryGetProperty("$ref", out _)) {
                        return prop.Name;
                    }
                }
            }
        }
        return null;
    }

    private string Flatten(JsonElement schema, string inlineName) {
        var name = schema.TryGetProperty("$ref", out var r) && r.ValueKind == JsonValueKind.String
            ? RefName(r.GetString()!)
            : inlineName;
        if (_flattened.ContainsKey(name)) {
            return name;
        }

        var fields = new List<ApiField>();
        var truncated = false;
        var queue = new Queue<(JsonElement Schema, string Prefix, int Depth, HashSet<string> Chain)>();
        queue.Enqueue((schema, "", 1, new HashSet<string>(StringComparer.Ordinal)));
        while (queue.Count > 0 && !truncated) {
            var (current, prefix, depth, chain) = queue.Dequeue();
            var resolved = Resolve(current, _schemas, out var refName);
            if (resolved is not { ValueKind: JsonValueKind.Object } obj ||
                !obj.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object) {
                continue;
            }
            var nextChain = refName is null ? chain : new HashSet<string>(chain, StringComparer.Ordinal) { refName };
            foreach (var prop in props.EnumerateObject()) {
                if (depth > 1 && fields.Count >= _maxFields) {
                    truncated = true;
                    break;
                }
                var fieldName = prefix + prop.Name;
                fields.Add(new ApiField(fieldName, TypeOf(prop.Value)));
                if (depth >= MaxSchemaDepth) {
                    continue;
                }
                var (child, isArray) = Str(prop.Value, "type") == "array" && prop.Value.TryGetProperty("items", out var items)
                    ? (items, true)
                    : (prop.Value, false);
                if (!IsObjectSchema(child)) {
                    continue;
                }
                var childRef = child.TryGetProperty("$ref", out var cr) && cr.ValueKind == JsonValueKind.String
                    ? RefName(cr.GetString()!)
                    : null;
                if (childRef is not null && nextChain.Contains(childRef)) {
                    continue;
                }
                queue.Enqueue((child, fieldName + (isArray ? "[]." : "."), depth + 1, nextChain));
            }
        }

        _flattened[name] = new ApiSchemaFields { Name = name, Fields = fields, Truncated = truncated };
        return name;
    }

    private static JsonElement? Resolve(JsonElement element, JsonElement components, out string? refName) {
        refName = null;
        var current = element;
        for (var hops = 0; hops < 16; hops++) {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty("$ref", out var r) ||
                r.ValueKind != JsonValueKind.String) {
                return current;
            }
            refName = RefName(r.GetString()!);
            if (components.ValueKind != JsonValueKind.Object || !components.TryGetProperty(refName, out var target)) {
                return null;
            }
            current = target;
        }
        return null;
    }

    private static string RefName(string reference) {
        var slash = reference.LastIndexOf('/');
        return slash >= 0 ? reference[(slash + 1)..] : reference;
    }

    private static string TypeOf(JsonElement schema) {
        if (schema.ValueKind != JsonValueKind.Object) {
            return "any";
        }
        if (schema.TryGetProperty("$ref", out var r) && r.ValueKind == JsonValueKind.String) {
            return "object<" + RefName(r.GetString()!) + ">";
        }
        var type = Str(schema, "type");
        if (type == "array") {
            return schema.TryGetProperty("items", out var items) ? "array<" + TypeOf(items) + ">" : "array";
        }
        if (type is null) {
            return schema.TryGetProperty("properties", out _) ? "object" : "any";
        }
        var format = Str(schema, "format");
        return format is "date-time" or "date" or "uuid" ? type + "(" + format + ")" : type;
    }

    private Dictionary<string, string> ResolveTagAreas(List<RawOperation> raw) {
        var segmentsByTag = new Dictionary<string, Dictionary<string, (string Spelling, int Count)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw) {
            if (r.Tag is null) {
                continue;
            }
            if (!segmentsByTag.TryGetValue(r.Tag, out var counts)) {
                counts = new Dictionary<string, (string, int)>(StringComparer.OrdinalIgnoreCase);
                segmentsByTag[r.Tag] = counts;
            }
            var segment = FirstSegment(r.Path);
            counts[segment] = counts.TryGetValue(segment, out var c) ? (c.Spelling, c.Count + 1) : (segment, 1);
        }
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, counts) in segmentsByTag) {
            result[tag] = _overlay.TagAliases.TryGetValue(tag, out var alias)
                ? alias
                : counts.Values.OrderByDescending(v => v.Count).ThenBy(v => v.Spelling, StringComparer.Ordinal).First().Spelling;
        }
        return result;
    }

    private List<ApiArea> BuildAreas(List<ApiOperation> operations) {
        var areas = new List<ApiArea>();
        foreach (var group in operations.GroupBy(o => o.Area, StringComparer.OrdinalIgnoreCase)) {
            var aliases = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in group) {
                if (op.Tag is not null) {
                    aliases.Add(op.Tag);
                }
                aliases.Add(FirstSegment(op.Path));
            }
            if (_overlay.AreaSynonyms.TryGetValue(group.Key, out var synonyms)) {
                aliases.UnionWith(synonyms);
            }
            foreach (var (tag, area) in _overlay.TagAliases) {
                if (string.Equals(area, group.Key, StringComparison.OrdinalIgnoreCase)) {
                    aliases.Add(tag);
                }
            }
            aliases.Remove(group.Key);
            areas.Add(new ApiArea { Name = group.Key, Aliases = [.. aliases] });
        }
        return areas;
    }

    private List<ApiParameter> MergeOverlayParameters(string opId, List<ApiParameter> parameters) {
        var merged = new List<ApiParameter>(parameters);
        foreach (var group in _overlay.ExtraParameters) {
            if (!group.Ops.Exists(o => string.Equals(o, opId, StringComparison.OrdinalIgnoreCase))) {
                continue;
            }
            foreach (var extra in group.Parameters) {
                var index = merged.FindIndex(p =>
                    string.Equals(p.Name, extra.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.In, extra.In, StringComparison.OrdinalIgnoreCase));
                if (index < 0) {
                    merged.Add(ToParameter(extra) with { FromOverlay = true });
                } else if (string.IsNullOrWhiteSpace(merged[index].Description) && extra.Description is not null) {
                    merged[index] = merged[index] with { Description = extra.Description };
                }
            }
        }
        return merged;
    }

    private static ApiParameter ToParameter(OverlayParameter p) => new() {
        Name = p.Name,
        In = p.In,
        Type = p.Type,
        Required = p.Required || p.In == "path",
        Description = p.Description,
        FromOverlay = true
    };

    private static ApiPagingStyle PagingOf(List<ApiParameter> parameters) {
        bool Has(string name) => parameters.Exists(p => p.In == "query" && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (Has("pageinate")) {
            return ApiPagingStyle.Pageinate;
        }
        if (Has("paginate")) {
            return ApiPagingStyle.Paginate;
        }
        return Has("page") || Has("page_no") ? ApiPagingStyle.Page : ApiPagingStyle.None;
    }

    private static string? ReadVersion(JsonElement root) {
        if (!root.TryGetProperty("info", out var info) || Str(info, "description") is not { } description) {
            return null;
        }
        var match = VersionPattern().Match(description);
        return match.Success ? match.Value : null;
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private string? Clean(string? text) {
        if (string.IsNullOrWhiteSpace(text)) {
            return null;
        }
        var cleaned = HtmlTag().Replace(text, " ");
        foreach (var target in _scrubbed) {
            cleaned = cleaned.Replace(target, "{instance}", StringComparison.OrdinalIgnoreCase);
        }
        cleaned = Whitespace().Replace(cleaned, " ").Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string[] ScrubTargets(string? instanceUrl) {
        if (string.IsNullOrWhiteSpace(instanceUrl) || !Uri.TryCreate(instanceUrl.Trim(), UriKind.Absolute, out var uri)) {
            return [];
        }
        return [uri.GetLeftPart(UriPartial.Authority), uri.Authority, uri.Host];
    }

    [GeneratedRegex(@"\b\d+\.\d+(?:\.\d+){1,2}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VersionPattern();

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();

    private sealed record RawOperation(
        string Method, string Path, string? Tag, string? Summary, List<ApiParameter> Parameters, ApiBody Body, string? WrapperKey);
}
