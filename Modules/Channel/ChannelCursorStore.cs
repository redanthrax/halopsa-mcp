using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;

namespace HaloPsaMcp.Modules.Channel;

internal sealed record ChannelCursor(string Server, DateTimeOffset Since, IReadOnlyList<string> RecentIds) {
    internal const int MaxRecentIds = 1000;

    internal ChannelCursor Advance(DateTimeOffset since, IEnumerable<string> processedIds) {
        var recent = RecentIds.Concat(processedIds).Distinct(StringComparer.Ordinal).ToList();
        return this with {
            Since = since > Since ? since : Since,
            RecentIds = recent.Count > MaxRecentIds ? recent[^MaxRecentIds..] : recent
        };
    }
}

internal sealed class ChannelCursorStore(string path) {
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal string Path => path;

    internal ChannelCursor Load(Uri server, DateTimeOffset start) {
        var key = server.AbsoluteUri;
        var fresh = new ChannelCursor(key, start, []);
        if (!File.Exists(path)) {
            return fresh;
        }
        try {
            var saved = JsonSerializer.Deserialize<ChannelCursor>(File.ReadAllText(path), Json);
            return saved is { RecentIds: not null } && string.Equals(saved.Server, key, StringComparison.Ordinal) ? saved : fresh;
        } catch (JsonException) {
            return fresh;
        }
    }

    internal void Save(ChannelCursor cursor) {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        UnixFilePermissions.TrySetDirectoryUserOnly(dir);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(cursor, Json));
        UnixFilePermissions.TrySetUserReadWrite(temp);
        File.Move(temp, path, overwrite: true);
    }
}
