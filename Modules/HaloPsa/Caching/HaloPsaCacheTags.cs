using System.Globalization;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>Tenant-wide invalidation tags: one agent's write evicts every agent's cached copy.</summary>
internal static class HaloPsaCacheTags {
    internal const string TicketsArea = "Tickets";
    internal const string ClientArea = "Client";
    internal const string AssetArea = "Asset";
    internal const string UsersArea = "Users";
    internal const string SiteArea = "Site";
    internal const string TicketTypeArea = "TicketType";
    internal const string TimesheetArea = "Timesheet";
    internal const string TimesheetEventArea = "TimesheetEvent";
    internal const string ActionsArea = "Actions";
    internal const string AttachmentArea = "Attachment";

    internal const string Sql = "c:sql";
    internal const string Mutable = "c:mutable";

    private const string CollectionPrefix = "c:";
    private const string EntityPrefix = "e:";
    private const string ResourcePrefix = "r:";

    internal static readonly string Tickets = Collection(TicketsArea);
    internal static readonly string Clients = Collection(ClientArea);
    internal static readonly string Assets = Collection(AssetArea);
    internal static readonly string Users = Collection(UsersArea);
    internal static readonly string Sites = Collection(SiteArea);
    internal static readonly string RequestTypes = Collection(TicketTypeArea);
    internal static readonly string Timesheets = Collection(TimesheetArea);
    internal static readonly string TimesheetEvents = Collection(TimesheetEventArea);
    internal static readonly string Actions = Collection(ActionsArea);
    internal static readonly string Attachments = Collection(AttachmentArea);

    private static readonly HashSet<string> NonResources = new(StringComparer.Ordinal) { "sql", "mutable" };

    private static readonly HashSet<string> WebhookResources = new(StringComparer.Ordinal) {
        Name(TicketsArea), Name(ClientArea), Name(AssetArea), Name(UsersArea), Name(SiteArea), Name(TicketTypeArea)
    };

    internal static string Name(string area) => area.Trim().ToLowerInvariant();

    internal static string Collection(string area) => CollectionPrefix + Name(area);

    internal static string Entity(string area, string id) => EntityPrefix + Name(area) + ":" + CanonicalId(id);

    internal static string Entity(string area, int id) => Entity(area, id.ToString(CultureInfo.InvariantCulture));

    /// <summary>Carried by every entry tagged with the area's collection or entity tags, so it evicts all of them.</summary>
    internal static string Resource(string area) => ResourcePrefix + Name(area);

    internal static string Ticket(int id) => Entity(TicketsArea, id);

    internal static string Client(int id) => Entity(ClientArea, id);

    internal static string Asset(int id) => Entity(AssetArea, id);

    internal static string User(int id) => Entity(UsersArea, id);

    internal static string RequestType(int id) => Entity(TicketTypeArea, id);

    internal static string Identity(string sessionId) => "i:" + sessionId;

    internal static string CanonicalId(string id) {
        var trimmed = id.Trim();
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n.ToString(CultureInfo.InvariantCulture)
            : trimmed;
    }

    /// <summary>The resource a <c>c:</c>, <c>e:</c> or <c>r:</c> tag belongs to, or null for any other tag.</summary>
    internal static string? ResourceOf(string tag) {
        string rest;
        if (tag.StartsWith(EntityPrefix, StringComparison.Ordinal)) {
            var separator = tag.IndexOf(':', EntityPrefix.Length);
            rest = separator < 0 ? "" : tag[EntityPrefix.Length..separator];
        } else if (tag.StartsWith(CollectionPrefix, StringComparison.Ordinal) || tag.StartsWith(ResourcePrefix, StringComparison.Ordinal)) {
            rest = tag[2..];
        } else {
            return null;
        }
        return rest.Length == 0 || NonResources.Contains(rest) ? null : rest;
    }

    /// <summary>True when every tag names a record type that HaloPSA webhooks report changes to.</summary>
    internal static bool IsWebhookCovered(IReadOnlyCollection<string> tags) =>
        tags.Count > 0 && tags.All(t => ResourceOf(t) is { } resource && WebhookResources.Contains(resource));
}
