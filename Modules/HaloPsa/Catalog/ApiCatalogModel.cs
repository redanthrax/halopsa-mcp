namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

/// <summary>Risk tiers in ascending order of severity.</summary>
internal enum ApiRiskTier {
    Read,
    ReadSensitive,
    Write,
    SideEffect,
    Admin,
    Destructive,
    Blocked
}

internal enum ApiBodyKind {
    None,
    Object,
    ArrayOfObject,
    Other
}

internal enum ApiPagingStyle {
    None,
    Pageinate,
    Paginate,
    Page
}

internal sealed record ApiParameter {
    public required string Name { get; init; }
    public required string In { get; init; }
    public required string Type { get; init; }
    public bool Required { get; init; }
    public string? Description { get; init; }
    public bool FromOverlay { get; init; }
}

internal sealed record ApiField(string Name, string Type);

internal sealed record ApiSchemaFields {
    public required string Name { get; init; }
    public required IReadOnlyList<ApiField> Fields { get; init; }
    public bool Truncated { get; init; }
}

internal sealed record ApiBody {
    public static readonly ApiBody None = new() { Kind = ApiBodyKind.None };

    public required ApiBodyKind Kind { get; init; }
    /// <summary>Key into <see cref="ApiCatalogData.Schemas"/>.</summary>
    public string? Schema { get; init; }
}

internal sealed record ApiOperation {
    public required string Id { get; init; }
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required string Area { get; init; }
    public string? Tag { get; init; }
    public string? Summary { get; init; }
    public required IReadOnlyList<ApiParameter> Parameters { get; init; }
    public required ApiBody Body { get; init; }
    public ApiPagingStyle Paging { get; init; }
    public string? WrapperKey { get; init; }
    public ApiRiskTier Tier { get; init; }
    public bool OffSpec { get; init; }
    public string? Note { get; init; }
}

internal sealed record ApiArea {
    public required string Name { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
}

/// <summary>The built catalog as persisted. Never holds the spec's servers or the instance URL.</summary>
internal sealed record ApiCatalogData {
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public required string SpecHash { get; init; }
    public required string OverlayHash { get; init; }
    public string? ApiVersion { get; init; }
    public required DateTimeOffset BuiltAt { get; init; }
    public required IReadOnlyList<ApiOperation> Operations { get; init; }
    public required IReadOnlyDictionary<string, ApiSchemaFields> Schemas { get; init; }
    public required IReadOnlyList<ApiArea> Areas { get; init; }
}
