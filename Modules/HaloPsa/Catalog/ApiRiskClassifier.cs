namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

/// <summary>
/// Heuristic risk tier: the most severe of the method's base tier and any matching overlay rule,
/// then tier overrides, then the block list, which always wins.
/// </summary>
internal sealed class ApiRiskClassifier {
    private readonly ApiCatalogOverlay _overlay;
    private readonly HashSet<string> _sensitiveAreas;
    private readonly HashSet<string> _adminAreas;

    internal ApiRiskClassifier(ApiCatalogOverlay overlay) {
        _overlay = overlay;
        _sensitiveAreas = new HashSet<string>(overlay.Sensitive.Areas, StringComparer.OrdinalIgnoreCase);
        _adminAreas = new HashSet<string>(overlay.Admin.Areas, StringComparer.OrdinalIgnoreCase);
    }

    internal ApiRiskTier Classify(string method, string path, string area) {
        if (BlockReason(method, path) is not null) {
            return ApiRiskTier.Blocked;
        }
        foreach (var rule in _overlay.TierOverrides) {
            if (ApiText.OpPatternMatch(rule.Pattern, method, path)) {
                return rule.Tier;
            }
        }
        return method.ToUpperInvariant() switch {
            "GET" or "HEAD" => InScope(_sensitiveAreas, _overlay.Sensitive.Paths, path, area)
                ? ApiRiskTier.ReadSensitive
                : ApiRiskTier.Read,
            "DELETE" => ApiRiskTier.Destructive,
            _ => WriteTier(path, area)
        };
    }

    internal string? BlockReason(string method, string path) {
        foreach (var rule in _overlay.Blocked) {
            if (ApiText.OpPatternMatch(rule.Pattern, method, path)) {
                return rule.Reason ?? "blocked";
            }
        }
        return null;
    }

    private ApiRiskTier WriteTier(string path, string area) {
        if (InScope(_adminAreas, _overlay.Admin.Paths, path, area)) {
            return ApiRiskTier.Admin;
        }
        return HasSideEffectKeyword(path) ? ApiRiskTier.SideEffect : ApiRiskTier.Write;
    }

    private static bool InScope(HashSet<string> areas, List<string> paths, string path, string area) =>
        areas.Contains(area) || paths.Exists(p => ApiText.GlobMatch(p, path));

    private bool HasSideEffectKeyword(string path) {
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (segment.StartsWith('{')) {
                continue;
            }
            foreach (var word in ApiText.Words(segment)) {
                foreach (var keyword in _overlay.SideEffectKeywords) {
                    if (word.StartsWith(keyword, StringComparison.Ordinal) || word.EndsWith(keyword, StringComparison.Ordinal)) {
                        return true;
                    }
                }
            }
        }
        return false;
    }
}
