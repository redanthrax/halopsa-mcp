using System.Text;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

internal sealed record ApiPathMatch(ApiOperation Operation, IReadOnlyDictionary<string, string> PathValues);

internal sealed record ApiSearchHit(ApiOperation Operation, double Score);

internal sealed record ApiSearchFilter {
    public string? Area { get; init; }
    public string? Method { get; init; }
    public ApiRiskTier? MaxTier { get; init; }
}

internal sealed record ApiAreaSummary(string Name, IReadOnlyList<string> Aliases, int Operations, int Get, int Post, int Delete);

internal sealed record ApiOperationDescription {
    public required ApiOperation Operation { get; init; }
    public required IReadOnlyList<ApiParameter> Parameters { get; init; }
    public required int TotalParameterCount { get; init; }
    public required IReadOnlyList<ApiField> Fields { get; init; }
    public required int TotalFieldCount { get; init; }
    public int MatchingFieldCount { get; init; }
    public bool SchemaTruncated { get; init; }
}

/// <summary>Read-only query surface over a built catalog.</summary>
internal sealed class ApiCatalog {
    internal const int DefaultDescribeLimit = 40;

    private const double PathWeight = 3;
    private const double AreaWeight = 4;
    private const double AliasWeight = 3;
    private const double MethodWeight = 1.5;
    private const double SummaryWeight = 1.5;
    private const double ParameterWeight = 0.75;
    private const double CompoundPartFactor = 0.6;

    private static readonly Dictionary<string, string[]> MethodWords = new(StringComparer.Ordinal) {
        ["GET"] = ["get", "list", "read", "fetch", "find", "search", "show", "view"],
        ["POST"] = ["post", "create", "update", "add", "save", "edit", "set", "new"],
        ["DELETE"] = ["delete", "remove", "destroy"]
    };

    private readonly Dictionary<string, ApiOperation> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, List<CompiledTemplate>> _templates = [];
    private readonly Dictionary<string, ApiArea> _areas = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(ApiOperation Op, Dictionary<string, double> Terms)> _index = [];
    private readonly HashSet<string> _commonFields;
    private readonly Dictionary<string, int> _commonFieldOrder;

    internal ApiCatalog(ApiCatalogData data, IEnumerable<string>? commonFields = null) {
        Data = data;
        var common = (commonFields ?? []).ToList();
        _commonFields = new HashSet<string>(common, StringComparer.OrdinalIgnoreCase);
        _commonFieldOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < common.Count; i++) {
            _commonFieldOrder.TryAdd(common[i], i);
        }
        foreach (var area in data.Areas) {
            _areas[area.Name] = area;
        }
        foreach (var op in data.Operations) {
            _byId.TryAdd(op.Id, op);
            var template = CompiledTemplate.Compile(op);
            if (!_templates.TryGetValue(template.Segments.Length, out var bucket)) {
                bucket = [];
                _templates[template.Segments.Length] = bucket;
            }
            bucket.Add(template);
            _index.Add((op, Terms(op)));
        }
    }

    public ApiCatalogData Data { get; }

    public IReadOnlyList<ApiOperation> Operations => Data.Operations;

    /// <summary>Looks up <c>METHOD /path</c>; the path may carry the <c>/api</c> prefix and any casing.</summary>
    public ApiOperation? Get(string opId) {
        if (string.IsNullOrWhiteSpace(opId)) {
            return null;
        }
        var trimmed = opId.Trim();
        var space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0) {
            return null;
        }
        var id = ApiCatalogBuilder.OpId(trimmed[..space], ApiCatalogBuilder.NormalizePath(trimmed[(space + 1)..]));
        return _byId.GetValueOrDefault(id);
    }

    /// <summary>Matches a concrete path such as <c>/api/Tickets/123</c> to its templates, best first.</summary>
    public IReadOnlyList<ApiPathMatch> Match(string path, string? method = null) {
        if (string.IsNullOrWhiteSpace(path)) {
            return [];
        }
        var bare = path.Split('?', 2)[0].Split('#', 2)[0];
        var segments = ApiCatalogBuilder.NormalizePath(bare).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!_templates.TryGetValue(segments.Length, out var bucket)) {
            return [];
        }
        var matches = new List<(ApiPathMatch Match, int Literals, int LiteralChars)>();
        foreach (var template in bucket) {
            if (method is not null && !string.Equals(template.Operation.Method, method, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            var values = template.TryMatch(segments);
            if (values is not null) {
                matches.Add((new ApiPathMatch(template.Operation, values), template.Literals, template.LiteralChars));
            }
        }
        return [.. matches
            .OrderByDescending(m => m.Literals)
            .ThenByDescending(m => m.LiteralChars)
            .ThenBy(m => MethodRank(m.Match.Operation.Method))
            .Select(m => m.Match)];
    }

    /// <summary>Weighted token search over path, area, aliases, summary and parameter names.</summary>
    public IReadOnlyList<ApiSearchHit> Search(string query, ApiSearchFilter? filter = null, int limit = 10) {
        var queryTerms = ApiText.Words(query).Select(ApiText.Stem).Distinct(StringComparer.Ordinal).ToList();
        if (queryTerms.Count == 0 || limit <= 0) {
            return [];
        }
        var candidates = _index.Where(e => Passes(e.Op, filter)).ToList();
        if (candidates.Count == 0) {
            return [];
        }

        var idf = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var term in queryTerms) {
            var df = _index.Count(e => e.Terms.Keys.Any(t => TermMatch(t, term) > 0));
            idf[term] = Math.Log(1 + ((double)_index.Count / Math.Max(1, df)));
        }

        var hits = new List<ApiSearchHit>();
        foreach (var (op, terms) in candidates) {
            double score = 0;
            var matched = 0;
            foreach (var q in queryTerms) {
                double best = 0;
                foreach (var (term, weight) in terms) {
                    var m = TermMatch(term, q);
                    if (m > 0) {
                        best = Math.Max(best, weight * m);
                    }
                }
                if (best > 0) {
                    matched++;
                    score += idf[q] * best;
                }
            }
            if (score <= 0) {
                continue;
            }
            if (matched == queryTerms.Count) {
                score *= 1.5;
            }
            hits.Add(new ApiSearchHit(op, Math.Round(score, 3)));
        }
        return [.. hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Operation.Path.Count(c => c == '/'))
            .ThenBy(h => MethodRank(h.Operation.Method))
            .ThenBy(h => h.Operation.Path, StringComparer.OrdinalIgnoreCase)
            .Take(limit)];
    }

    public IReadOnlyList<ApiAreaSummary> Areas() =>
        [.. Data.Operations
            .GroupBy(o => o.Area, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ApiAreaSummary(
                g.Key,
                _areas.TryGetValue(g.Key, out var area) ? area.Aliases : [],
                g.Count(),
                g.Count(o => o.Method == "GET"),
                g.Count(o => o.Method == "POST"),
                g.Count(o => o.Method == "DELETE")))
            .OrderByDescending(a => a.Operations)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// One operation with parameters and body fields trimmed to <paramref name="limit"/>, common fields first.
    /// <paramref name="filter"/> keeps only names containing it.
    /// </summary>
    public ApiOperationDescription? Describe(string opId, string? filter = null, int limit = DefaultDescribeLimit) {
        var op = Get(opId);
        if (op is null) {
            return null;
        }
        limit = Math.Max(1, limit);
        var hasFilter = !string.IsNullOrWhiteSpace(filter);

        var parameters = op.Parameters
            .Where(p => !hasFilter || p.Name.Contains(filter!, StringComparison.OrdinalIgnoreCase))
            .OrderBy(ParameterRank)
            .Take(limit)
            .ToList();

        IReadOnlyList<ApiField> allFields = [];
        var truncated = false;
        if (op.Body.Schema is { } schemaName && Data.Schemas.TryGetValue(schemaName, out var schema)) {
            allFields = schema.Fields;
            truncated = schema.Truncated;
        }
        var matching = allFields
            .Where(f => !hasFilter || f.Name.Contains(filter!, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var fields = matching
            .Select((f, i) => (Field: f, Index: i))
            .OrderBy(x => _commonFieldOrder.TryGetValue(x.Field.Name, out var rank) ? rank : int.MaxValue)
            .ThenBy(x => x.Field.Name.Contains('.', StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(x => x.Index)
            .Take(limit)
            .Select(x => x.Field)
            .ToList();

        return new ApiOperationDescription {
            Operation = op,
            Parameters = parameters,
            TotalParameterCount = op.Parameters.Count,
            Fields = fields,
            TotalFieldCount = allFields.Count,
            MatchingFieldCount = matching.Count,
            SchemaTruncated = truncated
        };
    }

    private int ParameterRank(ApiParameter p) {
        if (p.In == "path") {
            return 0;
        }
        if (p.Required) {
            return 1;
        }
        if (p.FromOverlay || _commonFields.Contains(p.Name)) {
            return 2;
        }
        return string.IsNullOrWhiteSpace(p.Description) ? 4 : 3;
    }

    private static bool Passes(ApiOperation op, ApiSearchFilter? filter) =>
        filter is null || (AreaMatches(op, filter) && MethodMatches(op, filter) && (filter.MaxTier is null || op.Tier <= filter.MaxTier));

    private static bool AreaMatches(ApiOperation op, ApiSearchFilter filter) =>
        filter.Area is null || string.Equals(op.Area, filter.Area, StringComparison.OrdinalIgnoreCase);

    private static bool MethodMatches(ApiOperation op, ApiSearchFilter filter) =>
        filter.Method is null || string.Equals(op.Method, filter.Method, StringComparison.OrdinalIgnoreCase);

    private static double TermMatch(string term, string query) {
        if (term.Length == 0) {
            return 0;
        }
        if (term == query) {
            return 1;
        }
        return query.Length >= 3 && term.StartsWith(query, StringComparison.Ordinal) ? 0.5 : 0;
    }

    private static int MethodRank(string method) => method switch {
        "GET" => 0,
        "POST" => 1,
        "DELETE" => 2,
        _ => 3
    };

    private Dictionary<string, double> Terms(ApiOperation op) {
        var terms = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(string? text, double weight, bool whole) {
            if (string.IsNullOrWhiteSpace(text)) {
                return;
            }
            var words = ApiText.Words(text);
            var wordWeight = whole && words.Count > 1 ? weight * CompoundPartFactor : weight;
            foreach (var word in words) {
                Put(ApiText.Stem(word), wordWeight);
            }
            if (whole) {
                var joined = new string([.. text.Where(char.IsLetterOrDigit)]).ToLowerInvariant();
                Put(ApiText.Stem(joined), weight);
            }
        }
        void Put(string term, double weight) {
            if (term.Length > 0 && (!terms.TryGetValue(term, out var existing) || existing < weight)) {
                terms[term] = weight;
            }
        }

        foreach (var segment in op.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => !s.StartsWith('{'))) {
            Add(segment, PathWeight, whole: true);
        }
        Add(op.Area, AreaWeight, whole: true);
        if (_areas.TryGetValue(op.Area, out var area)) {
            foreach (var alias in area.Aliases) {
                Add(alias, AliasWeight, whole: true);
            }
        }
        if (MethodWords.TryGetValue(op.Method, out var methodWords)) {
            foreach (var word in methodWords) {
                Put(word, MethodWeight);
            }
        }
        Add(op.Summary, SummaryWeight, whole: false);
        foreach (var parameter in op.Parameters) {
            Add(parameter.Name, ParameterWeight, whole: true);
        }
        return terms;
    }

    private sealed class CompiledTemplate {
        private readonly Regex?[] _patterns;
        private readonly string[][] _names;

        private CompiledTemplate(ApiOperation operation, string[] segments) {
            Operation = operation;
            Segments = segments;
            _patterns = new Regex?[segments.Length];
            _names = new string[segments.Length][];
            for (var i = 0; i < segments.Length; i++) {
                var segment = segments[i];
                if (!segment.Contains('{', StringComparison.Ordinal)) {
                    _names[i] = [];
                    Literals++;
                    LiteralChars += segment.Length;
                    continue;
                }
                var names = new List<string>();
                var pattern = new StringBuilder("^");
                var rest = segment;
                while (rest.Length > 0) {
                    var open = rest.IndexOf('{', StringComparison.Ordinal);
                    var close = open < 0 ? -1 : rest.IndexOf('}', open);
                    if (open < 0 || close < 0) {
                        pattern.Append(Regex.Escape(rest));
                        LiteralChars += rest.Length;
                        break;
                    }
                    pattern.Append(Regex.Escape(rest[..open])).Append("([^/]+?)");
                    LiteralChars += open;
                    names.Add(rest[(open + 1)..close]);
                    rest = rest[(close + 1)..];
                }
                pattern.Append('$');
                _names[i] = [.. names];
                _patterns[i] = new Regex(pattern.ToString(),
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            }
        }

        public ApiOperation Operation { get; }
        public string[] Segments { get; }
        public int Literals { get; private set; }
        public int LiteralChars { get; private set; }

        public static CompiledTemplate Compile(ApiOperation op) =>
            new(op, op.Path.Split('/', StringSplitOptions.RemoveEmptyEntries));

        public Dictionary<string, string>? TryMatch(string[] concrete) {
            Dictionary<string, string>? values = null;
            for (var i = 0; i < Segments.Length; i++) {
                var pattern = _patterns[i];
                if (pattern is null) {
                    if (!string.Equals(Segments[i], concrete[i], StringComparison.OrdinalIgnoreCase)) {
                        return null;
                    }
                    continue;
                }
                var match = pattern.Match(concrete[i]);
                if (!match.Success) {
                    return null;
                }
                values ??= new Dictionary<string, string>(StringComparer.Ordinal);
                for (var g = 0; g < _names[i].Length; g++) {
                    values[_names[i][g]] = Uri.UnescapeDataString(match.Groups[g + 1].Value);
                }
            }
            return values ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }
}
