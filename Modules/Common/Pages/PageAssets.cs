using System.Collections.Frozen;
using Microsoft.Net.Http.Headers;

namespace HaloPsaMcp.Modules.Common.Pages;

internal sealed record PageAsset(string ContentType, byte[] Content);

/// <summary>The stylesheet, fonts and icon the HTML pages use, embedded so every host serves them itself.</summary>
internal static class PageAssets {
    internal const string RoutePrefix = "/assets/";

    private static readonly FrozenDictionary<string, PageAsset> Assets = new[] {
        Load("pages.css", "text/css; charset=utf-8"),
        Load("favicon.svg", "image/svg+xml"),
        Load("FiraCode-Regular.woff2", "font/woff2"),
        Load("FiraCode-Medium.woff2", "font/woff2"),
        Load("FiraCode-SemiBold.woff2", "font/woff2")
    }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static int Count => Assets.Count;

    internal static PageAsset? Find(string? path) =>
        path?.StartsWith(RoutePrefix, StringComparison.Ordinal) == true
            ? Assets.GetValueOrDefault(path[RoutePrefix.Length..])
            : null;

    public static void MapPageAssets(this IEndpointRouteBuilder app) =>
        app.MapGet(RoutePrefix + "{name}", (string name, HttpContext context) => {
            if (Find(RoutePrefix + name) is not { } asset) {
                return Results.NotFound();
            }
            context.Response.Headers[HeaderNames.CacheControl] = "public, max-age=3600";
            return Results.Bytes(asset.Content, asset.ContentType);
        });

    private static KeyValuePair<string, PageAsset> Load(string name, string contentType) {
        using var stream = typeof(PageAssets).Assembly.GetManifestResourceStream("HaloPsaMcp.Pages." + name)
            ?? throw new InvalidOperationException($"Embedded page asset '{name}' is missing.");
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return new(name, new PageAsset(contentType, content.ToArray()));
    }
}
