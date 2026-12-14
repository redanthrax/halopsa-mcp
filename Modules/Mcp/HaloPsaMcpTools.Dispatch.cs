using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Appointments;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const int MaxAvailabilityWindowDays = 14;
    private const int MaxAgentsOnBoard = 50;

    internal sealed record TimeInterval(DateTimeOffset Start, DateTimeOffset End);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Find free scheduling slots and open ticket counts for one agent or a team across a UTC window (up to 14 days), respecting HALOPSA_TIMEZONE working hours.")]
    public static Task<string> HalopsaGetAgentAvailability(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Start of availability window in ISO 8601 UTC (e.g. 2026-12-14T14:00:00Z)")] string start_date,
        [Description("End of availability window in ISO 8601 UTC (max 14 days after start_date)")] string end_date,
        [Description("Optional single agent ID")] int? agent_id = null,
        [Description("Optional team name filter (case-insensitive)")] string? team = null,
        [Description("Minimum free slot length in minutes (15-480, default 60)")] int duration_minutes = 60,
        [Description("Local working day start hour in HALOPSA_TIMEZONE (0-23, default 8)")] int workday_start_hour = 8,
        [Description("Local working day end hour in HALOPSA_TIMEZONE (1-24, default 17)")] int workday_end_hour = 17,
        [Description("Include Saturday and Sunday working windows (default false)")] bool include_weekends = false,
        CancellationToken cancellationToken = default) {
        if (string.IsNullOrWhiteSpace(start_date) || string.IsNullOrWhiteSpace(end_date) ||
            !TryParseUtc(start_date, default, out var startUtc) || !TryParseUtc(end_date, default, out var endUtc)) {
            throw new ToolInputException("start_date and end_date must be ISO 8601 datetimes, e.g. 2026-12-14T14:00:00Z");
        }
        if (endUtc <= startUtc) {
            throw new ToolInputException("end_date must be after start_date");
        }
        if (endUtc - startUtc > TimeSpan.FromDays(MaxAvailabilityWindowDays)) {
            throw new ToolInputException($"window cannot exceed {MaxAvailabilityWindowDays} days");
        }
        if (agent_id is <= 0) {
            throw new ToolInputException("agent_id must be a positive integer");
        }
        if (duration_minutes is < 15 or > 480) {
            throw new ToolInputException("duration_minutes must be between 15 and 480");
        }
        if (workday_start_hour is < 0 or > 23 || workday_end_hour is < 1 or > 24 || workday_end_hour <= workday_start_hour) {
            throw new ToolInputException("workday_start_hour (0-23) must be less than workday_end_hour (1-24)");
        }

        var cleanTeam = Blank(team);
        var zone = OrgTimeZone.Configured ?? TimeZoneInfo.Utc;
        var minSlot = TimeSpan.FromMinutes(duration_minutes);

        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var apptParams = new Dictionary<string, string> {
                ["start_date"] = startUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["end_date"] = endUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            };
            if (agent_id is { } aid) {
                apptParams["agents"] = aid.ToString(CultureInfo.InvariantCulture);
            }

            var ticketParams = new Dictionary<string, string> { ["open_only"] = "true" };
            if (agent_id is { } filterAgent) {
                ticketParams["agent_id"] = filterAgent.ToString(CultureInfo.InvariantCulture);
            }
            if (cleanTeam is not null) {
                ticketParams["team"] = cleanTeam;
            }

            var agentsTask = HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.Reference, "/api/Agent", new Dictionary<string, string>(), 200,
                [HaloPsaCacheTags.Collection("Agent")], cancellationToken);
            var apptsTask = HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Appointment", apptParams, 200,
                [HaloPsaCacheTags.Collection("Appointment")], cancellationToken);
            var ticketsTask = HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Tickets", ticketParams, 200,
                [HaloPsaCacheTags.Tickets], cancellationToken);

            await Task.WhenAll(agentsTask, apptsTask, ticketsTask).ConfigureAwait(false);

            var agentsPage = await agentsTask.ConfigureAwait(false);
            var apptsPage = await apptsTask.ConfigureAwait(false);
            var ticketsPage = await ticketsTask.ConfigureAwait(false);
            var agents = FilterActiveAgents(agentsPage.Rows, agent_id, cleanTeam).Take(MaxAgentsOnBoard).ToList();
            var appointments = apptsPage.Rows;
            var openTickets = ticketsPage.Rows;

            var workingWindows = BuildWorkingWindows(startUtc, endUtc, zone, workday_start_hour, workday_end_hour, include_weekends);

            var results = agents.Select(agent => {
                var id = HaloPsaJson.Int(agent, "id")!.Value;
                var agentAppts = appointments.Where(a => ListAppointmentsHandler.ForAgent(a, id)).ToList();
                var busy = MergeIntervals(agentAppts
                    .Select(ParseAppointmentInterval)
                    .OfType<TimeInterval>()
                    .Select(i => ClipInterval(i, startUtc, endUtc))
                    .OfType<TimeInterval>());
                var freeSlots = ComputeFreeSlots(workingWindows, busy, minSlot);
                var openCount = openTickets.Count(t => HaloPsaJson.Int(t, "agent_id") == id);
                var totalBusyMinutes = (int)Math.Round(busy.Sum(b => (b.End - b.Start).TotalMinutes));
                var totalFreeMinutes = (int)Math.Round(freeSlots.Sum(f => (f.End - f.Start).TotalMinutes));

                return new {
                    agent_id = id,
                    name = HaloPsaJson.String(agent, "name"),
                    team = HaloPsaJson.String(agent, "team"),
                    open_ticket_count = openCount,
                    busy_count = agentAppts.Count,
                    total_busy_minutes = totalBusyMinutes,
                    total_free_minutes = totalFreeMinutes,
                    free_slots = freeSlots.Select(s => new {
                        start_utc = s.Start.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                        end_utc = s.End.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                        duration_minutes = (int)Math.Round((s.End - s.Start).TotalMinutes)
                    }).ToList()
                };
            })
            .OrderByDescending(a => a.free_slots.Count > 0)
            .ThenByDescending(a => a.total_free_minutes)
            .ThenBy(a => a.open_ticket_count)
            .ToList();

            var envelope = new JsonObject {
                ["window_start_utc"] = startUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["window_end_utc"] = endUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["timezone"] = zone.Id,
                ["min_duration_minutes"] = duration_minutes,
                ["agent_count"] = results.Count,
                ["agents"] = JsonSerializer.SerializeToNode(results)
            };
            ApiRedactor.Redact(envelope);
            return ApiOutputLimiter.Render(envelope, "agents");
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a PSA dispatch board snapshot for a day: unassigned open tickets ordered by priority alongside each agent's open load and scheduled appointments.")]
    public static Task<string> HalopsaGetDispatchBoard(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Optional date YYYY-MM-DD in HALOPSA_TIMEZONE (defaults to today)")] string? date = null,
        [Description("Optional team name filter (case-insensitive)")] string? team = null,
        [Description("Maximum unassigned tickets to include (1-200, default 50)")] int ticket_limit = 50,
        CancellationToken cancellationToken = default) {
        if (ticket_limit is < 1 or > 200) {
            throw new ToolInputException("ticket_limit must be between 1 and 200");
        }
        var zone = OrgTimeZone.Configured ?? TimeZoneInfo.Utc;
        DateOnly targetDate;
        if (string.IsNullOrWhiteSpace(date)) {
            targetDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        } else if (!DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out targetDate)) {
            throw new ToolInputException("date must be formatted as YYYY-MM-DD");
        }

        var localStart = targetDate.ToDateTime(TimeOnly.MinValue);
        var localEnd = localStart.AddDays(1);
        var dayStartUtc = new DateTimeOffset(localStart - zone.GetUtcOffset(localStart), TimeSpan.Zero);
        var dayEndUtc = new DateTimeOffset(localEnd - zone.GetUtcOffset(localEnd), TimeSpan.Zero);
        var cleanTeam = Blank(team);

        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var ticketParams = new Dictionary<string, string> { ["open_only"] = "true" };
            if (cleanTeam is not null) {
                ticketParams["team"] = cleanTeam;
            }
            var apptParams = new Dictionary<string, string> {
                ["start_date"] = dayStartUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["end_date"] = dayEndUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            };

            var ticketsTask = HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Tickets", ticketParams, 200,
                [HaloPsaCacheTags.Tickets], cancellationToken);
            var agentsTask = HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.Reference, "/api/Agent", new Dictionary<string, string>(), 200,
                [HaloPsaCacheTags.Collection("Agent")], cancellationToken);
            var apptsTask = HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Appointment", apptParams, 200,
                [HaloPsaCacheTags.Collection("Appointment")], cancellationToken);

            await Task.WhenAll(ticketsTask, agentsTask, apptsTask).ConfigureAwait(false);

            var ticketsPage = await ticketsTask.ConfigureAwait(false);
            var agentsPage = await agentsTask.ConfigureAwait(false);
            var apptsPage = await apptsTask.ConfigureAwait(false);
            var tickets = ticketsPage.Rows;
            if (cleanTeam is not null) {
                tickets = tickets.Where(t => string.Equals(HaloPsaJson.String(t, "team")?.Trim(), cleanTeam, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            var agents = FilterActiveAgents(agentsPage.Rows, agentId: null, cleanTeam).Take(MaxAgentsOnBoard).ToList();
            var appointments = apptsPage.Rows;

            var unassigned = tickets
                .Where(IsUnassignedTicket)
                .OrderBy(t => HaloPsaJson.Int(t, "priority_id") ?? int.MaxValue)
                .ThenBy(t => HaloPsaJson.String(t, "dateoccurred") ?? "", StringComparer.Ordinal)
                .Take(ticket_limit)
                .Select(t => TrimFields(t, HaloPsaMcpConstants.TicketSummaryFields))
                .ToList();

            var workload = agents.Select(agent => {
                var id = HaloPsaJson.Int(agent, "id")!.Value;
                var assigned = tickets.Where(t => HaloPsaJson.Int(t, "agent_id") == id && !IsUnassignedTicket(t)).ToList();
                var highPriority = assigned.Count(t => HaloPsaJson.Int(t, "priority_id") is > 0 and <= 2);
                var agentAppts = appointments
                    .Where(a => ListAppointmentsHandler.ForAgent(a, id))
                    .Select(a => new {
                        id = HaloPsaJson.Int(a, "id"),
                        subject = HaloPsaJson.String(a, "subject"),
                        start_date = HaloPsaJson.String(a, "start_date"),
                        end_date = HaloPsaJson.String(a, "end_date"),
                        ticket_id = HaloPsaJson.Int(a, "ticket_id")
                    })
                    .OrderBy(a => a.start_date ?? "", StringComparer.Ordinal)
                    .ToList();

                return new {
                    agent_id = id,
                    name = HaloPsaJson.String(agent, "name"),
                    team = HaloPsaJson.String(agent, "team"),
                    open_ticket_count = assigned.Count,
                    high_priority_count = highPriority,
                    appointment_count = agentAppts.Count,
                    appointments = agentAppts
                };
            })
            .OrderBy(a => a.open_ticket_count)
            .ThenBy(a => a.appointment_count)
            .ToList();

            var envelope = new JsonObject {
                ["date"] = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["timezone"] = zone.Id,
                ["team"] = cleanTeam,
                ["unassigned_count"] = unassigned.Count,
                ["unassigned_tickets"] = JsonSerializer.SerializeToNode(unassigned),
                ["agent_count"] = workload.Count,
                ["agents"] = JsonSerializer.SerializeToNode(workload)
            };
            ApiRedactor.Redact(envelope);
            return ApiOutputLimiter.Render(envelope, "unassigned_tickets");
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Assign a HaloPSA ticket to an agent (and optional team) and schedule a linked calendar appointment in one atomic dispatch workflow. Checks for calendar conflicts and refuses double-booking unless allow_overlap=true, then reads the ticket back to confirm assignment.")]
    public static Task<string> HalopsaDispatchTicket(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("HaloPSA ticket ID to dispatch")] int ticket_id,
        [Description("Target technician agent ID")] int agent_id,
        [Description("Appointment start datetime in ISO 8601 UTC (e.g. 2026-12-14T16:00:00Z)")] string start_date,
        [Description("Appointment end datetime in ISO 8601 UTC (e.g. 2026-12-14T17:00:00Z)")] string end_date,
        [Description("Optional team name to set on the ticket")] string? team = null,
        [Description("Optional appointment subject (defaults to 'Ticket #<id>: <summary>')")] string? subject = null,
        [Description("Optional appointment notes")] string? note = null,
        [Description("Optional location")] string? location = null,
        [Description("Optional appointment type ID")] int? appointment_type_id = null,
        [Description("Set true to override calendar conflict detection (default false)")] bool allow_overlap = false,
        CancellationToken cancellationToken = default) {
        RequirePositive(ticket_id, "ticket_id");
        RequirePositive(agent_id, "agent_id");
        if (string.IsNullOrWhiteSpace(start_date) || string.IsNullOrWhiteSpace(end_date) ||
            !TryParseUtc(start_date, default, out var startUtc) || !TryParseUtc(end_date, default, out var endUtc)) {
            throw new ToolInputException("start_date and end_date must be ISO 8601 datetimes, e.g. 2026-12-14T16:00:00Z");
        }
        if (endUtc <= startUtc) {
            throw new ToolInputException("end_date must be after start_date");
        }

        var startIso = startUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var endIso = endUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var cleanTeam = Blank(team);

        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var ticket = await client.GetAsync<JsonElement>($"/api/Tickets/{ticket_id}", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (HaloPsaJson.Int(ticket, "id") is not > 0) {
                throw new ToolInputException($"Ticket {ticket_id} was not found.");
            }

            if (!allow_overlap) {
                var apptQuery = new Dictionary<string, string> {
                    ["agents"] = agent_id.ToString(CultureInfo.InvariantCulture),
                    ["start_date"] = startIso,
                    ["end_date"] = endIso
                };
                var existing = await HaloPsaPaging.FetchAsync(
                    client, HaloPsaCacheTier.List, "/api/Appointment", apptQuery, 100,
                    [HaloPsaCacheTags.Collection("Appointment")], cancellationToken).ConfigureAwait(false);

                var conflicts = existing.Rows
                    .Where(a => ListAppointmentsHandler.ForAgent(a, agent_id))
                    .Select(a => (Row: a, Interval: ParseAppointmentInterval(a)))
                    .Where(x => x.Interval is { } iv && iv.Start < endUtc && iv.End > startUtc)
                    .Select(x => new {
                        id = HaloPsaJson.Int(x.Row, "id"),
                        subject = HaloPsaJson.String(x.Row, "subject"),
                        start_date = HaloPsaJson.String(x.Row, "start_date"),
                        end_date = HaloPsaJson.String(x.Row, "end_date"),
                        ticket_id = HaloPsaJson.Int(x.Row, "ticket_id")
                    })
                    .ToList();

                if (conflicts.Count > 0) {
                    return ToJson(new {
                        dispatched = false,
                        conflict = true,
                        ticket_id,
                        agent_id,
                        start_date = startIso,
                        end_date = endIso,
                        conflicting_appointments = conflicts,
                        message = $"Agent {agent_id} already has {conflicts.Count} overlapping appointment(s) in this window. Pick another slot via halopsa_get_agent_availability or pass allow_overlap=true."
                    });
                }
            }

            var ticketUpdate = new Dictionary<string, object> {
                ["id"] = ticket_id,
                ["agent_id"] = agent_id
            };
            if (cleanTeam is not null) {
                ticketUpdate["team"] = cleanTeam;
            }
            await client.PostAsync<JsonElement>("/api/Tickets", new[] { ticketUpdate }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var ticketSummary = Blank(HaloPsaJson.String(ticket, "summary"));
            var effectiveSubject = Blank(subject)
                ?? (ticketSummary is not null ? $"Ticket #{ticket_id}: {ticketSummary}" : $"Ticket #{ticket_id}");

            var apptBody = new Dictionary<string, object> {
                ["subject"] = effectiveSubject,
                ["start_date"] = startIso,
                ["end_date"] = endIso,
                ["agent_id"] = agent_id,
                ["ticket_id"] = ticket_id
            };
            SetIfPositive(apptBody, "client_id", HaloPsaJson.Int(ticket, "client_id"));
            SetIfPositive(apptBody, "site_id", HaloPsaJson.Int(ticket, "site_id"));
            SetIfPositive(apptBody, "user_id", HaloPsaJson.Int(ticket, "user_id"));
            SetIfText(apptBody, "note", note);
            SetIfText(apptBody, "location", location);
            SetIfPositive(apptBody, "appointment_type_id", appointment_type_id);

            var savedAppt = await client.PostAsync<JsonElement>("/api/Appointment", new[] { apptBody }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var apptFirst = HaloPsaJson.First(savedAppt) ?? savedAppt;
            var appointmentId = HaloPsaJson.Int(apptFirst, "id");

            await client.InvalidateCacheAsync(
                [HaloPsaCacheTags.Ticket(ticket_id), HaloPsaCacheTags.Tickets, HaloPsaCacheTags.Collection("Appointment")],
                cancellationToken).ConfigureAwait(false);

            var readBack = await client.GetAsync<JsonElement>($"/api/Tickets/{ticket_id}", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var actualAgent = HaloPsaJson.Int(readBack, "agent_id");
            var actualTeam = HaloPsaJson.String(readBack, "team");

            return ToJson(new {
                dispatched = true,
                conflict = false,
                verified_by_read_back = true,
                assignment_verified = actualAgent == agent_id,
                ticket_id,
                agent_id,
                actual_agent_id = actualAgent,
                team = actualTeam,
                appointment_id = appointmentId,
                subject = effectiveSubject,
                start_date = startIso,
                end_date = endIso
            });
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Read a HaloPSA ticket's custom fields (customfields) cleanly with secret-like values redacted. Useful for structured service requests such as quarantine releases, onboarding, or access requests.")]
    public static Task<string> HalopsaGetTicketCustomFields(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("HaloPSA ticket ID")] int ticket_id,
        [Description("Include empty/blank custom fields (default false)")] bool include_empty = false,
        CancellationToken cancellationToken = default) {
        RequirePositive(ticket_id, "ticket_id");
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(
                HaloPsaCacheTier.Entity,
                $"/api/Tickets/{ticket_id}",
                new Dictionary<string, string> { ["includedetails"] = "true" },
                [HaloPsaCacheTags.Ticket(ticket_id)],
                cancellationToken).ConfigureAwait(false);

            var fields = new JsonArray();
            if (data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("customfields", out var rawFields) &&
                rawFields.ValueKind == JsonValueKind.Array) {
                foreach (var cf in rawFields.EnumerateArray().Where(el => el.ValueKind == JsonValueKind.Object)) {
                    var cfName = HaloPsaJson.String(cf, "name");
                    var cfLabel = HaloPsaJson.String(cf, "label");
                    var valueNode = cf.TryGetProperty("value", out var val) ? JsonSerializer.SerializeToNode(val) : null;
                    var display = Blank(HaloPsaJson.String(cf, "display"));
                    var hasValue = display is not null || (valueNode is not null && !string.IsNullOrWhiteSpace(valueNode.ToString()));
                    if (!include_empty && !hasValue) {
                        continue;
                    }
                    var isSecret = (!string.IsNullOrEmpty(cfName) && ApiRedactor.IsSecretName(cfName)) ||
                        (!string.IsNullOrEmpty(cfLabel) && ApiRedactor.IsSecretName(cfLabel));
                    fields.Add(new JsonObject {
                        ["id"] = HaloPsaJson.Int(cf, "id"),
                        ["name"] = cfName,
                        ["label"] = cfLabel,
                        ["value"] = isSecret && hasValue ? ApiRedactor.Mask : valueNode,
                        ["display"] = isSecret && display is not null ? ApiRedactor.Mask : display
                    });
                }
            }

            var envelope = new JsonObject {
                ["ticket_id"] = ticket_id,
                ["summary"] = HaloPsaJson.String(data, "summary"),
                ["count"] = fields.Count,
                ["custom_fields"] = fields
            };
            ApiRedactor.Redact(envelope);
            return ApiOutputLimiter.Render(envelope, "custom_fields");
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List child or linked tickets under a parent HaloPSA ticket (read-only).")]
    public static Task<string> HalopsaListChildTickets(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Parent HaloPSA ticket ID")] int parent_id,
        [Description("Only return open child tickets (default false)")] bool open_only = false,
        [Description("Maximum child tickets to return (1-500, default 50)")] int limit = 50,
        CancellationToken cancellationToken = default) {
        RequirePositive(parent_id, "parent_id");
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var parameters = new Dictionary<string, string> {
                ["parent_id"] = parent_id.ToString(CultureInfo.InvariantCulture)
            };
            if (open_only) {
                parameters["open_only"] = "true";
            }
            var page = (await HaloPsaPaging.FetchAsync(
                    client, HaloPsaCacheTier.List, "/api/Tickets", parameters, limit,
                    [HaloPsaCacheTags.Tickets, HaloPsaCacheTags.Ticket(parent_id)], cancellationToken).ConfigureAwait(false))
                .RecheckField("parent_id", parent_id);
            return RenderRows("child_tickets", new PagedListResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck),
                HaloPsaMcpConstants.TicketSummaryFields);
        }, cancellationToken);
    }

    internal static List<TimeInterval> MergeIntervals(IEnumerable<TimeInterval> intervals) {
        var sorted = intervals
            .Where(i => i.End > i.Start)
            .OrderBy(i => i.Start)
            .ThenBy(i => i.End)
            .ToList();
        if (sorted.Count == 0) {
            return [];
        }
        var merged = new List<TimeInterval> { sorted[0] };
        foreach (var next in sorted.Skip(1)) {
            var last = merged[^1];
            if (next.Start <= last.End) {
                if (next.End > last.End) {
                    merged[^1] = new TimeInterval(last.Start, next.End);
                }
            } else {
                merged.Add(next);
            }
        }
        return merged;
    }

    internal static List<TimeInterval> BuildWorkingWindows(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        TimeZoneInfo zone,
        int workdayStartHour,
        int workdayEndHour,
        bool includeWeekends) {
        var localStart = TimeZoneInfo.ConvertTime(startUtc, zone).DateTime;
        var localEnd = TimeZoneInfo.ConvertTime(endUtc, zone).DateTime;
        var windows = new List<TimeInterval>();

        for (var day = localStart.Date; day <= localEnd.Date; day = day.AddDays(1)) {
            if (!includeWeekends && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) {
                continue;
            }
            var workStartLocal = day.AddHours(workdayStartHour);
            var workEndLocal = day.AddHours(workdayEndHour);
            var workStartUtc = new DateTimeOffset(workStartLocal - zone.GetUtcOffset(workStartLocal), TimeSpan.Zero);
            var workEndUtc = new DateTimeOffset(workEndLocal - zone.GetUtcOffset(workEndLocal), TimeSpan.Zero);
            if (ClipInterval(new TimeInterval(workStartUtc, workEndUtc), startUtc, endUtc) is { } clipped) {
                windows.Add(clipped);
            }
        }
        return windows;
    }

    internal static List<TimeInterval> ComputeFreeSlots(
        IReadOnlyList<TimeInterval> workingWindows,
        IReadOnlyList<TimeInterval> mergedBusy,
        TimeSpan minDuration) {
        var free = new List<TimeInterval>();
        foreach (var window in workingWindows) {
            var cursor = window.Start;
            foreach (var busy in mergedBusy.Where(b => b.End > window.Start && b.Start < window.End)) {
                if (busy.Start > cursor && busy.Start - cursor >= minDuration) {
                    free.Add(new TimeInterval(cursor, busy.Start));
                }
                if (busy.End > cursor) {
                    cursor = busy.End;
                }
            }
            if (window.End > cursor && window.End - cursor >= minDuration) {
                free.Add(new TimeInterval(cursor, window.End));
            }
        }
        return free;
    }

    private static TimeInterval? ClipInterval(TimeInterval interval, DateTimeOffset startUtc, DateTimeOffset endUtc) {
        var s = interval.Start < startUtc ? startUtc : interval.Start;
        var e = interval.End > endUtc ? endUtc : interval.End;
        return e > s ? new TimeInterval(s, e) : null;
    }

    private static TimeInterval? ParseAppointmentInterval(JsonElement row) {
        var startRaw = HaloPsaJson.String(row, "start_date");
        var endRaw = HaloPsaJson.String(row, "end_date");
        if (string.IsNullOrWhiteSpace(startRaw) || string.IsNullOrWhiteSpace(endRaw) ||
            !TryParseUtc(startRaw, default, out var s) || !TryParseUtc(endRaw, default, out var e) ||
            e <= s) {
            return null;
        }
        return new TimeInterval(s, e);
    }

    private static IEnumerable<JsonElement> FilterActiveAgents(IReadOnlyList<JsonElement> rows, int? agentId, string? team) =>
        rows.Where(a => {
            var id = HaloPsaJson.Int(a, "id");
            if (id is not > 0) {
                return false;
            }
            if (IsFlagTrue(a, "isdisabled") || IsFlagTrue(a, "inactive")) {
                return false;
            }
            var name = HaloPsaJson.String(a, "name");
            if (string.Equals(name?.Trim(), "Unassigned", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            if (agentId is { } wanted && id != wanted) {
                return false;
            }
            if (team is not null && !string.Equals(HaloPsaJson.String(a, "team")?.Trim(), team, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            return true;
        });

    private static bool IsUnassignedTicket(JsonElement ticket) {
        var agentId = HaloPsaJson.Int(ticket, "agent_id");
        if (agentId is null or <= 0) {
            return true;
        }
        var agentName = HaloPsaJson.String(ticket, "agent_name");
        return string.Equals(agentName?.Trim(), "Unassigned", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFlagTrue(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(property, out var val) &&
        val.ValueKind == JsonValueKind.True;
}
