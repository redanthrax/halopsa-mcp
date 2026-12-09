using System.Globalization;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>Tenant-wide invalidation tags: one agent's write evicts every agent's cached copy.</summary>
internal static class HaloPsaCacheTags {
    internal const string Tickets = "c:ticket";
    internal const string Timesheets = "c:timesheet";
    internal const string Sql = "c:sql";
    internal const string Mutable = "c:mutable";

    internal static string Ticket(int id) => "e:ticket:" + id.ToString(CultureInfo.InvariantCulture);

    internal static string Identity(string sessionId) => "i:" + sessionId;
}
