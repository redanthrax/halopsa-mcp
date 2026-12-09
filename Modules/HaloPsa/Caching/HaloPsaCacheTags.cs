using System.Globalization;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>Tenant-wide invalidation tags: one agent's write evicts every agent's cached copy.</summary>
internal static class HaloPsaCacheTags {
    internal const string Tickets = "c:ticket";
    internal const string Clients = "c:client";
    internal const string Assets = "c:asset";
    internal const string Users = "c:user";
    internal const string Sites = "c:site";
    internal const string RequestTypes = "c:requesttype";
    internal const string Timesheets = "c:timesheet";
    internal const string Sql = "c:sql";
    internal const string Mutable = "c:mutable";

    private const string TicketPrefix = "e:ticket:";
    private const string ClientPrefix = "e:client:";
    private const string AssetPrefix = "e:asset:";

    private static readonly HashSet<string> WebhookCollections = new(StringComparer.Ordinal) {
        Tickets, Clients, Assets, Users, Sites, RequestTypes
    };

    internal static string Ticket(int id) => TicketPrefix + id.ToString(CultureInfo.InvariantCulture);

    internal static string Client(int id) => ClientPrefix + id.ToString(CultureInfo.InvariantCulture);

    internal static string Asset(int id) => AssetPrefix + id.ToString(CultureInfo.InvariantCulture);

    internal static string Identity(string sessionId) => "i:" + sessionId;

    /// <summary>True when every tag names a record type that HaloPSA webhooks report changes to.</summary>
    internal static bool IsWebhookCovered(IReadOnlyCollection<string> tags) =>
        tags.Count > 0 && tags.All(t =>
            WebhookCollections.Contains(t) ||
            t.StartsWith(TicketPrefix, StringComparison.Ordinal) ||
            t.StartsWith(ClientPrefix, StringComparison.Ordinal) ||
            t.StartsWith(AssetPrefix, StringComparison.Ordinal));
}
