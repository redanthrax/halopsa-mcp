using System.Text;

namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

internal static class ApiText {
    /// <summary>Case-insensitive wildcard match where <c>*</c> matches any run of characters, including <c>/</c>.</summary>
    internal static bool GlobMatch(string pattern, string value) {
        int p = 0, v = 0, star = -1, mark = 0;
        while (v < value.Length) {
            if (p < pattern.Length && pattern[p] == '*') {
                star = p++;
                mark = v;
            } else if (p < pattern.Length && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(value[v])) {
                p++;
                v++;
            } else if (star >= 0) {
                p = star + 1;
                v = ++mark;
            } else {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') {
            p++;
        }
        return p == pattern.Length;
    }

    /// <summary>Matches an op pattern (<c>METHOD /path</c>, <c>* /path</c> or a bare path) against an operation.</summary>
    internal static bool OpPatternMatch(string pattern, string method, string path) {
        var space = pattern.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0) {
            return GlobMatch(pattern, path);
        }
        var patternMethod = pattern[..space];
        return (patternMethod == "*" || string.Equals(patternMethod, method, StringComparison.OrdinalIgnoreCase))
            && GlobMatch(pattern[(space + 1)..].Trim(), path);
    }

    /// <summary>Splits identifiers and prose into lowercase words, breaking on camelCase and non-alphanumerics.</summary>
    internal static List<string> Words(string? text) {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text)) {
            return words;
        }
        var current = new StringBuilder();
        void Flush() {
            if (current.Length > 0) {
                words.Add(current.ToString().ToLowerInvariant());
                current.Clear();
            }
        }
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (!char.IsLetterOrDigit(c)) {
                Flush();
                continue;
            }
            if (current.Length > 0) {
                var prev = text[i - 1];
                var lowerToUpper = char.IsUpper(c) && (char.IsLower(prev) || char.IsDigit(prev));
                var acronymEnd = char.IsUpper(c) && char.IsUpper(prev) && i + 1 < text.Length && char.IsLower(text[i + 1]);
                var digitBoundary = char.IsDigit(c) != char.IsDigit(prev);
                if (lowerToUpper || acronymEnd || digitBoundary) {
                    Flush();
                }
            }
            current.Append(c);
        }
        Flush();
        return words;
    }

    /// <summary>Crude plural folding so "tickets" and "ticket" meet.</summary>
    internal static string Stem(string word) {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal)) {
            return word[..^3] + "y";
        }
        if (word.Length > 3 && word[^1] == 's' && word[^2] != 's') {
            return word[..^1];
        }
        return word;
    }
}
