namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>Sessions are stamped with the server version that created them; an upgrade retires older ones.</summary>
internal static class SessionVersion {
    internal static bool IsRetired(string? stamp, string current) =>
        Compare(string.IsNullOrWhiteSpace(stamp) ? "0.0.0" : stamp, current) < 0;

    // SemVer 2.0 precedence; an unparseable version never retires a session.
    internal static int Compare(string left, string right) {
        if (!TryParse(left, out var leftCore, out var leftPre) || !TryParse(right, out var rightCore, out var rightPre)) {
            return 0;
        }
        var core = leftCore.CompareTo(rightCore);
        if (core != 0) {
            return core;
        }
        if (leftPre.Length == 0 || rightPre.Length == 0) {
            return rightPre.Length.CompareTo(leftPre.Length) switch { 0 => 0, var c => Math.Sign(c) };
        }
        for (var i = 0; i < Math.Min(leftPre.Length, rightPre.Length); i++) {
            var part = ComparePart(leftPre[i], rightPre[i]);
            if (part != 0) {
                return part;
            }
        }
        return leftPre.Length.CompareTo(rightPre.Length);
    }

    private static int ComparePart(string left, string right) {
        var leftNumeric = long.TryParse(left, out var leftNumber);
        var rightNumeric = long.TryParse(right, out var rightNumber);
        return (leftNumeric, rightNumeric) switch {
            (true, true) => leftNumber.CompareTo(rightNumber),
            (true, false) => -1,
            (false, true) => 1,
            _ => string.CompareOrdinal(left, right)
        };
    }

    private static bool TryParse(string text, out Version core, out string[] prerelease) {
        var withoutBuild = text.Trim().TrimStart('v', 'V').Split('+')[0];
        var dash = withoutBuild.IndexOf('-');
        var coreText = dash < 0 ? withoutBuild : withoutBuild[..dash];
        prerelease = dash < 0 ? [] : withoutBuild[(dash + 1)..].Split('.');
        return Version.TryParse(coreText, out core!) && coreText.Count(c => c == '.') == 2;
    }
}
