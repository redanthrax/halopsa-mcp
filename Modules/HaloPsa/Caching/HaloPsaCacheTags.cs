using System.Globalization;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>
/// Invalidation tags. Tags are scoped to the tenant but not to the agent, so one agent's
/// write evicts every agent's cached copy of the affected data.
/// </summary>
internal static class HaloPsaCacheTags {
    internal const string Tickets = "c:ticket";
    internal const string Timesheets = "c:timesheet";
    internal const string Sql = "c:sql";
    internal const string Mutable = "c:mutable";

    internal static string Ticket(int id) => "e:ticket:" + id.ToString(CultureInfo.InvariantCulture);

    internal static string Identity(string sessionId) => "i:" + sessionId;
}
