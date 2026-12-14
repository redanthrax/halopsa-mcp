using System.Globalization;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// Zero-dependency standard 5-field cron schedule parser and matcher:
/// <c>minute hour day-of-month month day-of-week</c>.
/// Supports <c>*</c>, <c>*/n</c>, single values, <c>a-b</c>, <c>a-b/n</c>, comma lists,
/// month names (<c>JAN</c>–<c>DEC</c>), and weekday names (<c>SUN</c>–<c>SAT</c>, with both 0 and 7 as Sunday).
/// </summary>
internal sealed class CronSchedule {
    private static readonly Dictionary<string, int> MonthNames = new(StringComparer.OrdinalIgnoreCase) {
        ["JAN"] = 1, ["FEB"] = 2, ["MAR"] = 3, ["APR"] = 4, ["MAY"] = 5, ["JUN"] = 6,
        ["JUL"] = 7, ["AUG"] = 8, ["SEP"] = 9, ["OCT"] = 10, ["NOV"] = 11, ["DEC"] = 12
    };

    private static readonly Dictionary<string, int> DayOfWeekNames = new(StringComparer.OrdinalIgnoreCase) {
        ["SUN"] = 0, ["MON"] = 1, ["TUE"] = 2, ["WED"] = 3, ["THU"] = 4, ["FRI"] = 5, ["SAT"] = 6
    };

    private readonly bool[] _minutes;
    private readonly bool[] _hours;
    private readonly bool[] _daysOfMonth;
    private readonly bool[] _months;
    private readonly bool[] _daysOfWeek;
    private readonly bool _domWildcard;
    private readonly bool _dowWildcard;

    private CronSchedule(
        string expression,
        bool[] minutes,
        bool[] hours,
        bool[] daysOfMonth,
        bool[] months,
        bool[] daysOfWeek,
        bool domWildcard,
        bool dowWildcard) {
        Expression = expression;
        _minutes = minutes;
        _hours = hours;
        _daysOfMonth = daysOfMonth;
        _months = months;
        _daysOfWeek = daysOfWeek;
        _domWildcard = domWildcard;
        _dowWildcard = dowWildcard;
    }

    public string Expression { get; }

    internal static bool TryParse(string? expression, out CronSchedule? schedule, out string? error) {
        schedule = null;
        if (string.IsNullOrWhiteSpace(expression)) {
            error = "cron expression is empty";
            return false;
        }
        var trimmed = expression.Trim();
        var fields = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5) {
            error = $"cron expression '{trimmed}' must have exactly 5 fields (minute hour day-of-month month day-of-week)";
            return false;
        }

        if (!TryParseField(fields[0], 0, 59, null, normalizeSevenToZero: false, out var minutes, out _, out error) ||
            !TryParseField(fields[1], 0, 23, null, normalizeSevenToZero: false, out var hours, out _, out error) ||
            !TryParseField(fields[2], 1, 31, null, normalizeSevenToZero: false, out var dom, out var domWildcard, out error) ||
            !TryParseField(fields[3], 1, 12, MonthNames, normalizeSevenToZero: false, out var months, out _, out error) ||
            !TryParseField(fields[4], 0, 7, DayOfWeekNames, normalizeSevenToZero: true, out var dow, out var dowWildcard, out error)) {
            error = $"invalid cron expression '{trimmed}': {error}";
            return false;
        }

        schedule = new CronSchedule(trimmed, minutes, hours, dom, months, dow, domWildcard, dowWildcard);
        error = null;
        return true;
    }

    /// <summary>Returns true when <paramref name="localTime"/> matches this schedule (minute precision).</summary>
    internal bool Matches(DateTime localTime) {
        if (!_months[localTime.Month] || !_hours[localTime.Hour] || !_minutes[localTime.Minute]) {
            return false;
        }
        var domMatch = _daysOfMonth[localTime.Day];
        var dowMatch = _daysOfWeek[(int)localTime.DayOfWeek];
        if (!_domWildcard && !_dowWildcard) {
            // Standard Vixie cron: if both DOM and DOW are restricted, either matching fires.
            return domMatch || dowMatch;
        }
        return domMatch && dowMatch;
    }

    /// <summary>Finds the next UTC timestamp strictly after <paramref name="afterUtc"/> when this schedule fires in <paramref name="zone"/>.</summary>
    internal DateTimeOffset? NextOccurrence(DateTimeOffset afterUtc, TimeZoneInfo zone) {
        ArgumentNullException.ThrowIfNull(zone);
        var startUtc = new DateTimeOffset(
            afterUtc.UtcDateTime.Year, afterUtc.UtcDateTime.Month, afterUtc.UtcDateTime.Day,
            afterUtc.UtcDateTime.Hour, afterUtc.UtcDateTime.Minute, 0, TimeSpan.Zero).AddMinutes(1);
        var limit = startUtc.AddYears(4);
        var current = startUtc;
        while (current <= limit) {
            var local = TimeZoneInfo.ConvertTime(current, zone).DateTime;
            if (!_months[local.Month]) {
                var nextMonthLocal = new DateTime(local.Year, local.Month, 1, 0, 0, 0).AddMonths(1);
                current = AdvanceToLocal(nextMonthLocal, current, zone);
                continue;
            }
            var domMatch = _daysOfMonth[local.Day];
            var dowMatch = _daysOfWeek[(int)local.DayOfWeek];
            var dayMatches = !_domWildcard && !_dowWildcard ? (domMatch || dowMatch) : (domMatch && dowMatch);
            if (!dayMatches) {
                var nextDayLocal = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0).AddDays(1);
                current = AdvanceToLocal(nextDayLocal, current, zone);
                continue;
            }
            if (!_hours[local.Hour]) {
                var nextHourLocal = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0).AddHours(1);
                current = AdvanceToLocal(nextHourLocal, current, zone);
                continue;
            }
            if (_minutes[local.Minute]) {
                return current;
            }
            current = current.AddMinutes(1);
        }
        return null;
    }

    private static DateTimeOffset AdvanceToLocal(DateTime targetLocal, DateTimeOffset currentUtc, TimeZoneInfo zone) {
        var offset = zone.GetUtcOffset(targetLocal);
        var candidate = new DateTimeOffset(targetLocal - offset, TimeSpan.Zero);
        // Handle DST spring-forward/fall-back safely by always moving forward by at least 1 minute.
        return candidate > currentUtc ? candidate : currentUtc.AddMinutes(1);
    }

    private static bool TryParseField(
        string raw,
        int min,
        int max,
        Dictionary<string, int>? names,
        bool normalizeSevenToZero,
        out bool[] values,
        out bool isWildcard,
        out string? error) {
        var size = normalizeSevenToZero ? 7 : max + 1;
        values = new bool[size];
        isWildcard = raw == "*";
        error = null;

        var segments = raw.Split(',');
        if (segments.Length == 0) {
            error = "empty field";
            return false;
        }

        foreach (var segment in segments) {
            if (string.IsNullOrWhiteSpace(segment)) {
                error = $"empty item in '{raw}'";
                return false;
            }
            var slashParts = segment.Split('/');
            if (slashParts.Length > 2) {
                error = $"invalid step syntax '{segment}'";
                return false;
            }
            var step = 1;
            if (slashParts.Length == 2 &&
                (!int.TryParse(slashParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out step) || step <= 0)) {
                error = $"invalid step '{slashParts[1]}' in '{segment}'";
                return false;
            }

            var rangePart = slashParts[0];
            int start;
            int end;
            if (rangePart == "*") {
                start = min;
                end = normalizeSevenToZero ? 6 : max;
            } else if (rangePart.Contains('-', StringComparison.Ordinal)) {
                var bounds = rangePart.Split('-');
                if (bounds.Length != 2 ||
                    !TryParseAtom(bounds[0], min, max, names, out start) ||
                    !TryParseAtom(bounds[1], min, max, names, out end)) {
                    error = $"invalid range '{rangePart}'";
                    return false;
                }
                if (normalizeSevenToZero && end == 7 && start <= 6) {
                    // e.g. 5-7 means Fri, Sat, Sun
                } else if (start > end) {
                    error = $"range start {start} exceeds end {end} in '{rangePart}'";
                    return false;
                }
            } else {
                if (!TryParseAtom(rangePart, min, max, names, out start)) {
                    error = $"invalid value '{rangePart}'";
                    return false;
                }
                end = slashParts.Length == 2 ? (normalizeSevenToZero ? 6 : max) : start;
                if (normalizeSevenToZero && start == 7 && slashParts.Length == 2) {
                    start = 0;
                }
            }

            for (var v = start; v <= end; v += step) {
                var idx = normalizeSevenToZero && v == 7 ? 0 : v;
                values[idx] = true;
            }
        }

        if (!values.Any(v => v)) {
            error = $"field '{raw}' matches no values";
            return false;
        }
        return true;
    }

    private static bool TryParseAtom(string token, int min, int max, Dictionary<string, int>? names, out int value) {
        if (names is not null && names.TryGetValue(token, out value)) {
            return true;
        }
        return int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            && value >= min
            && value <= max;
    }
}
