namespace HaloPsaMcp.Modules.Common.Security;

internal static class LogValue {
    public static string Clean(string? value) =>
        string.IsNullOrEmpty(value)
            ? ""
            : value.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);

    public static string Path(string? endpoint) => Clean(endpoint?.Split('?', 2)[0]);
}
