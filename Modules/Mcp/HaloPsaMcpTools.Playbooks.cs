using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Triggers;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const int PlaybooksMaxLimit = 200;

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("List Ticket Playbooks stored in PostgreSQL (AI-learned recurring solutions and custom MSP procedures for investigations, mailbox/access requests, dispatch, scheduling, etc.), ordered by pinned status and match count.")]
    public static async Task<string> HalopsaPlaybooksList(
        PatternHub playbooks,
        [Description("Optional kind filter (e.g. solution, procedure, investigation, dispatch, scheduling, or any custom kind)")] string? kind = null,
        [Description("Optional status filter: active, pinned, disabled, or all (default all)")] string? status = null,
        [Description("Only return playbooks with match_count >= min_count")] int? min_count = null,
        [Description("Optional client ID filter")] int? client_id = null,
        [Description("Optional full-text search query")] string? search = null,
        [Description("Max playbooks to return (1-200, default 50)")] int limit = 50,
        CancellationToken cancellationToken = default) {
        if (PlaybooksUnavailable(playbooks) is { } unavailable) {
            return unavailable;
        }
        if (limit is < 1 or > PlaybooksMaxLimit) {
            throw new ToolInputException($"limit must be 1-{PlaybooksMaxLimit}");
        }
        PatternStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase)) {
            if (!PatternIds.TryParseStatus(status, out var parsedStatus)) {
                throw new ToolInputException("status must be active, pinned, disabled, or all");
            }
            statusFilter = parsedStatus;
        }
        var cleanKind = Blank(kind)?.ToLowerInvariant();
        var rows = await playbooks.Store!.ListAsync(playbooks.Halo!.Tenant,
            new PatternQuery(cleanKind, statusFilter, min_count, client_id, Blank(search), limit), cancellationToken)
            .ConfigureAwait(false);

        return JsonSerializer.Serialize(new {
            configured = true,
            backend = playbooks.Store.Backend,
            default_min_count = playbooks.Options.DefaultMinCountThreshold,
            kinds = playbooks.Options.Kinds.Select(k => new {
                name = k.Name,
                enabled = k.Enabled,
                description = k.Description,
                min_count = k.MinCount ?? playbooks.Options.DefaultMinCountThreshold,
                default_action = PatternIds.FormatActionMode(k.DefaultAction),
                trigger_name = k.TriggerName,
                scope = PatternIds.FormatScope(k.Scope)
            }),
            count = rows.Count,
            playbooks = rows.Select(p => PlaybookView(p, playbooks.Options.DefaultMinCountThreshold))
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Get full details of one Ticket Playbook (sanitized guidance/steps, sample ticket IDs, match count, threshold, action mode, tags, and custom JSON metadata).")]
    public static async Task<string> HalopsaPlaybookGet(
        PatternHub playbooks,
        [Description("Playbook ID (pb_...)")] string id,
        CancellationToken cancellationToken = default) {
        if (PlaybooksUnavailable(playbooks) is { } unavailable) {
            return unavailable;
        }
        var cleanId = CheckPlaybookId(id);
        var playbook = await playbooks.Store!.GetAsync(playbooks.Halo!.Tenant, cleanId, cancellationToken).ConfigureAwait(false)
            ?? throw new ToolInputException($"Ticket Playbook '{cleanId}' was not found.");
        return JsonSerializer.Serialize(new {
            playbook = PlaybookView(playbook, playbooks.Options.DefaultMinCountThreshold)
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Create, customize, pin, or disable a Ticket Playbook of any kind (solution, procedure, investigation, dispatch, scheduling, or custom). Use this when a tech or manager wants future matching tickets (e.g. quarantine release investigations, adding a user to a shared mailbox, recurring fixes) to automatically receive a private guidance note (private_note), create a WF-XXXXXX proposal (proposal), or invoke an external skill runner (trigger). Turning on automation (active or pinned with private_note, proposal or trigger) asks the user first when the client can.")]
    public static async Task<string> HalopsaPlaybookUpsert(
        PatternHub playbooks,
        IMcpResourceNotifier? notifier,
        [Description("Playbook kind (e.g. solution, procedure, investigation, dispatch, scheduling, or custom lowercase name)")] string kind,
        [Description("Short descriptive title (max 140 chars, no customer PII)")] string title,
        [Description("Recurring request, symptom, or workflow summary (max 600 chars, no customer PII)")] string problem_summary,
        [Description("Sanitized step-by-step guidance, checklist, or solution text posted to future tickets (max 3000 chars)")] string guidance,
        [Description("Optional existing playbook ID (pb_...) to update")] string? id = null,
        [Description("Optional normalized fingerprint slug (auto-derived from title when omitted)")] string? fingerprint = null,
        [Description("Optional HaloPSA category_1 hint")] string? category_1 = null,
        [Description("Optional HaloPSA ticket_type_id hint")] int? ticket_type_id = null,
        [Description("Optional HaloPSA team hint")] string? team = null,
        [Description("Optional client ID to scope this playbook to one customer (omit for tenant-wide)")] int? client_id = null,
        [Description("Optional comma-separated keywords (up to 10)")] string? tags_csv = null,
        [Description("Optional JSON object with custom structured fields (e.g. {\"team\":\"Network\",\"priority_id\":2})")] string? metadata_json = null,
        [Description("Optional initial or overridden match_count (default keeps existing or 1)")] int? match_count = null,
        [Description("Optional per-playbook threshold override before auto-apply (1-1000)")] int? min_count = null,
        [Description("Action mode once active/pinned: private_note (default), proposal, trigger, or suggest_only")] string? action_mode = null,
        [Description("Trigger name from halopsa_triggers_list when action_mode=trigger")] string? trigger_name = null,
        [Description("Playbook status: active (auto-applies once match_count >= min_count), pinned (applies immediately on the next ticket), or disabled")] string? status = null,
        ApiPolicy? policy = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        if (PlaybooksUnavailable(playbooks) is { } unavailable) {
            return unavailable;
        }
        var cleanKind = Blank(kind)?.ToLowerInvariant() ?? "";
        if (!PatternIds.IsValidKind(cleanKind)) {
            throw new ToolInputException("kind must be 1-48 lowercase characters of a-z, 0-9, - or _");
        }
        var cleanTitle = SanitizeSingleLine(title, "title", 140);
        var cleanSummary = Blank(problem_summary) ?? throw new ToolInputException("problem_summary is required");
        if (cleanSummary.Length > 600) {
            throw new ToolInputException("problem_summary must be at most 600 characters");
        }
        var cleanGuidance = Blank(guidance) ?? throw new ToolInputException("guidance is required");
        if (cleanGuidance.Length > 3000) {
            throw new ToolInputException("guidance must be at most 3000 characters");
        }

        var existingId = Blank(id) is { } rawId ? CheckPlaybookId(rawId) : null;
        var existing = existingId is not null
            ? await playbooks.Store!.GetAsync(playbooks.Halo!.Tenant, existingId, cancellationToken).ConfigureAwait(false)
            : null;

        var resolvedAction = existing?.ActionMode ?? PatternActionMode.PrivateNote;
        if (Blank(action_mode) is { } rawAction) {
            if (!PatternIds.TryParseActionMode(rawAction, out resolvedAction)) {
                throw new ToolInputException("action_mode must be private_note, proposal, trigger, or suggest_only");
            }
        }
        var resolvedTrigger = Blank(trigger_name) ?? existing?.TriggerName;
        if (resolvedAction == PatternActionMode.Trigger && string.IsNullOrEmpty(resolvedTrigger)) {
            throw new ToolInputException("trigger_name is required when action_mode is 'trigger'");
        }

        var resolvedStatus = existing?.Status ?? PatternStatus.Active;
        if (Blank(status) is { } rawStatus) {
            if (!PatternIds.TryParseStatus(rawStatus, out resolvedStatus)) {
                throw new ToolInputException("status must be active, pinned, or disabled");
            }
        }

        if (min_count is <= 0 or > 1000) {
            throw new ToolInputException("min_count must be between 1 and 1000");
        }
        if (match_count is <= 0) {
            throw new ToolInputException("match_count must be a positive integer");
        }
        CheckOptionalPositive(ticket_type_id, "ticket_type_id");
        CheckOptionalPositive(client_id, "client_id");

        JsonObject? metadata = existing?.Metadata;
        if (!string.IsNullOrWhiteSpace(metadata_json)) {
            try {
                metadata = JsonNode.Parse(metadata_json) as JsonObject
                    ?? throw new ToolInputException("metadata_json must be a JSON object");
            } catch (JsonException) {
                throw new ToolInputException("metadata_json must be valid JSON");
            }
        }

        var record = new PatternRecord {
            Id = existing?.Id ?? PatternIds.NewId(),
            Tenant = playbooks.Halo!.Tenant,
            Kind = cleanKind,
            Fingerprint = PatternIds.NormalizeFingerprint(Blank(fingerprint) ?? existing?.Fingerprint ?? cleanTitle),
            Title = cleanTitle,
            ProblemSummary = cleanSummary,
            Guidance = cleanGuidance,
            Category1 = Blank(category_1) ?? existing?.Category1,
            TicketTypeId = ticket_type_id ?? existing?.TicketTypeId,
            Team = Blank(team) ?? existing?.Team,
            ClientId = client_id ?? existing?.ClientId,
            Tags = tags_csv is null ? (existing?.Tags ?? []) : PatternLearner.ParseTagsCsv(tags_csv),
            Metadata = metadata,
            MatchCount = match_count ?? existing?.MatchCount ?? 1,
            MinCount = min_count ?? existing?.MinCount,
            ActionMode = resolvedAction,
            TriggerName = resolvedTrigger,
            Status = resolvedStatus,
            SampleTicketIds = existing?.SampleTicketIds ?? []
        };

        if (ActivatesAutomation(record, existing)) {
            var canAsk = McpInteractions.CanAsk(server);
            if (canAsk || policy?.Options.RequireHumanConfirmation == true) {
                var outcome = await McpInteractions.TryConfirmAsync(server, ActivationPrompt(record,
                    playbooks.Options.Kinds.FirstOrDefault(k => k.Name == cleanKind)?.MinCount ?? playbooks.Options.DefaultMinCountThreshold), cancellationToken).ConfigureAwait(false);
                if (outcome != ElicitationOutcome.Confirmed) {
                    return JsonSerializer.Serialize(new {
                        saved = false,
                        message = outcome switch {
                            ElicitationOutcome.Declined => "The user declined. Nothing was saved.",
                            _ when !canAsk => NoHumanConfirmation + " Save it with status=disabled or action_mode=suggest_only instead.",
                            _ => "Nothing was saved. The confirmation prompt couldn't be shown to the user; try again."
                        }
                    }, EventJsonOptions);
                }
            }
        }

        var saved = await playbooks.Store!.UpsertAsync(playbooks.Halo.Tenant, record, cancellationToken).ConfigureAwait(false);
        if (notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.PlaybooksCatalogUri], cancellationToken).ConfigureAwait(false);
        }

        var configuredKind = playbooks.Options.Kinds.FirstOrDefault(
            k => string.Equals(k.Name, cleanKind, StringComparison.Ordinal));
        var explicitlyDisabled = configuredKind is { Enabled: false };
        var enabledKinds = playbooks.Options.Kinds.Where(k => k.Enabled).Select(k => k.Name).ToArray();
        var warning = explicitlyDisabled
            ? $"Kind '{cleanKind}' is explicitly disabled in the server's playbooks config, so this playbook will not auto-match incoming tickets until '{cleanKind}' is enabled or the playbook is saved under an enabled kind ({string.Join(", ", enabledKinds)}) or a custom kind name."
            : null;

        return JsonSerializer.Serialize(new {
            saved = true,
            auto_match_active = !explicitlyDisabled && saved.Status != PatternStatus.Disabled,
            warning,
            playbook = PlaybookView(saved, playbooks.Options.DefaultMinCountThreshold)
        }, EventJsonOptions);
    }

    private static bool Automates(PatternRecord p) =>
        p.Status != PatternStatus.Disabled && p.ActionMode != PatternActionMode.SuggestOnly;

    private static bool ActivatesAutomation(PatternRecord record, PatternRecord? existing) =>
        Automates(record)
        && (existing is null || !Automates(existing) || existing.Status != record.Status || existing.ActionMode != record.ActionMode
            || !string.Equals(existing.TriggerName, record.TriggerName, StringComparison.Ordinal));

    private static string ActivationPrompt(PatternRecord p, int defaultMinCount) {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"Turn on Ticket Playbook '{p.Title}' (kind: {p.Kind})? Status: {PatternIds.FormatStatus(p.Status)}; " +
            $"action: {PatternIds.FormatActionMode(p.ActionMode)}"));
        if (p.TriggerName is { } trigger && p.ActionMode == PatternActionMode.Trigger) {
            text.Append(" (trigger ").Append(trigger).Append(')');
        }
        text.Append(p.Status == PatternStatus.Pinned
            ? "; applies on the next matching ticket."
            : string.Create(CultureInfo.InvariantCulture, $"; applies once it has matched {p.MinCount ?? defaultMinCount} tickets."));
        var criteria = new List<string>();
        if (p.Category1 is { } category) {
            criteria.Add("category " + category);
        }
        if (p.TicketTypeId is { } type) {
            criteria.Add(string.Create(CultureInfo.InvariantCulture, $"ticket type {type}"));
        }
        if (p.Team is { } team) {
            criteria.Add("team " + team);
        }
        criteria.Add(p.ClientId is { } client ? string.Create(CultureInfo.InvariantCulture, $"client {client}") : "all clients");
        if (p.Tags.Count > 0) {
            criteria.Add("tags " + string.Join(", ", p.Tags));
        }
        text.Append("\nMatches: ").Append(McpInteractions.Clip(string.Join("; ", criteria) + ". " + p.ProblemSummary));
        text.Append("\nGuidance: ").Append(McpInteractions.Clip(p.Guidance));
        return text.ToString();
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description("Delete a Ticket Playbook from PostgreSQL by its playbook ID (pb_...).")]
    public static async Task<string> HalopsaPlaybookDelete(
        PatternHub playbooks,
        IMcpResourceNotifier? notifier,
        [Description("Playbook ID (pb_...) to delete")] string id,
        CancellationToken cancellationToken = default) {
        if (PlaybooksUnavailable(playbooks) is { } unavailable) {
            return unavailable;
        }
        var cleanId = CheckPlaybookId(id);
        var deleted = await playbooks.Store!.DeleteAsync(playbooks.Halo!.Tenant, cleanId, cancellationToken).ConfigureAwait(false);
        if (deleted && notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.PlaybooksCatalogUri], cancellationToken).ConfigureAwait(false);
        }
        return JsonSerializer.Serialize(new { deleted, id = cleanId }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Find matching Ticket Playbooks for a HaloPSA ticket_id or free-text query. By default returns fast PostgreSQL full-text candidates (zero LLM tokens); pass use_ai=true with ticket_id to also run AI confidence verification.")]
    public static async Task<string> HalopsaPlaybookMatch(
        PatternHub playbooks,
        [Description("HaloPSA ticket ID to match (provide ticket_id or query)")] int? ticket_id = null,
        [Description("Free-text problem or request description to search (provide ticket_id or query)")] string? query = null,
        [Description("Optional playbook kind filter (omit to search across all enabled and custom kinds)")] string? kind = null,
        [Description("Optional client ID filter (when omitted on free-text queries, searches across tenant-wide and client-scoped playbooks; automatically derived when ticket_id is set)")] int? client_id = null,
        [Description("Include playbooks still below their min_count threshold (default false)")] bool include_learning = false,
        [Description("When true with ticket_id, also ask the connected AI model to pick the best confident match (default false)")] bool use_ai = false,
        [Description("Maximum candidate playbooks to return (1-25, default 10)")] int limit = 10,
        CancellationToken cancellationToken = default) {
        if (PlaybooksUnavailable(playbooks) is { } unavailable) {
            return unavailable;
        }
        if (ticket_id is null && string.IsNullOrWhiteSpace(query)) {
            throw new ToolInputException("provide either ticket_id or query");
        }
        if (ticket_id is <= 0) {
            throw new ToolInputException("ticket_id must be a positive integer");
        }
        CheckOptionalPositive(client_id, "client_id");
        if (limit is < 1 or > 25) {
            throw new ToolInputException("limit must be between 1 and 25");
        }

        var kindsToSearch = await ResolveSearchKindsAsync(
            playbooks, kind, readyOnly: !include_learning, cancellationToken).ConfigureAwait(false);

        int? effectiveClientId = client_id;
        string? category1 = null;
        int? ticketTypeId = null;
        string? team = null;
        var searchText = Blank(query) ?? "";
        JsonElement? loadedTicket = null;

        if (ticket_id is { } tid) {
            loadedTicket = await playbooks.Halo!.GetTicketAsync(tid, cancellationToken).ConfigureAwait(false)
                ?? throw new ToolInputException($"Ticket {tid} was not found.");
            effectiveClientId = HaloPsaJson.Int(loadedTicket.Value, "client_id") ?? client_id;
            category1 = HaloPsaJson.String(loadedTicket.Value, "category_1");
            ticketTypeId = HaloPsaJson.Int(loadedTicket.Value, "tickettype_id");
            team = HaloPsaJson.String(loadedTicket.Value, "team");
            searchText = string.IsNullOrEmpty(searchText) ? (HaloPsaJson.String(loadedTicket.Value, "summary") ?? "") : searchText;
        }

        var includeAllClients = ticket_id is null && effectiveClientId is null;
        var candidates = new List<PatternRecord>();
        foreach (var k in kindsToSearch) {
            var defaultMin = k.MinCount ?? playbooks.Options.DefaultMinCountThreshold;
            var found = await playbooks.Store!.SearchCandidatesAsync(playbooks.Halo!.Tenant, new PatternCandidateQuery(
                Kind: k.Name,
                ClientId: effectiveClientId,
                Category1: category1,
                TicketTypeId: ticketTypeId,
                Team: team,
                SearchText: searchText,
                Limit: limit,
                ReadyOnly: !include_learning,
                DefaultMinCount: defaultMin,
                RequireRelevance: true,
                IncludeAllClients: includeAllClients), cancellationToken).ConfigureAwait(false);
            candidates.AddRange(found);
        }

        var distinct = candidates
            .GroupBy(c => c.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(c => c.Status == PatternStatus.Pinned)
            .ThenByDescending(c => c.MatchCount)
            .Take(limit)
            .ToList();

        PatternMatchResult? aiMatch = null;
        if (use_ai && loadedTicket is { } ticketEl && playbooks.Matcher is not null) {
            foreach (var k in kindsToSearch) {
                aiMatch = await playbooks.Matcher.MatchTicketAsync(ticketEl, k, include_learning, cancellationToken).ConfigureAwait(false);
                if (aiMatch is not null) {
                    break;
                }
            }
        }

        return JsonSerializer.Serialize(new {
            kind = Blank(kind)?.ToLowerInvariant(),
            ticket_id,
            candidate_count = distinct.Count,
            ai_match = aiMatch is null ? null : new {
                playbook_id = aiMatch.Pattern.Id,
                kind = aiMatch.Pattern.Kind,
                title = aiMatch.Pattern.Title,
                confidence = aiMatch.Confidence,
                reason = aiMatch.Reason,
                match_count = aiMatch.Pattern.MatchCount,
                guidance = aiMatch.Pattern.Guidance
            },
            playbooks = distinct.Select(c => PlaybookView(c, playbooks.Options.DefaultMinCountThreshold))
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Run on-demand AI Ticket Playbook learning on a single ticket_id or backfill recent closed HaloPSA tickets. Defaults to dry_run=true for backfill, accurately reporting already_observed, filtered_out, and would_analyze tickets before spending model tokens. Supports include/exclude filters to skip alert, digest, or billing tickets.")]
    public static async Task<string> HalopsaPlaybooksLearn(
        PatternHub playbooks,
        [Description("Specific ticket ID to learn from (omit to backfill recent closed tickets)")] int? ticket_id = null,
        [Description("Playbook kind to learn into (default: first enabled kind, typically solution)")] string? kind = null,
        [Description("Max recent closed tickets to scan during backfill (1-100, default 20)")] int limit = 20,
        [Description("How many days back to search closed tickets during backfill (1-365, default 30)")] int days_back = 30,
        [Description("Optional client ID filter for backfill")] int? client_id = null,
        [Description("Optional team filter for backfill")] string? team = null,
        [Description("Optional comma-separated ticket type IDs to include during backfill (e.g. '1,2')")] string? ticket_type_ids = null,
        [Description("Optional comma-separated ticket type IDs to exclude during backfill (e.g. '5,12')")] string? exclude_ticket_type_ids = null,
        [Description("Optional comma-separated team names to exclude during backfill")] string? exclude_teams = null,
        [Description("Optional comma-separated categories to exclude during backfill")] string? exclude_categories = null,
        [Description("Optional comma-separated case-insensitive summary/title substrings to exclude during backfill (e.g. 'Alert,Digest,Invoice')")] string? exclude_summary_contains = null,
        [Description("When true (default for backfill), previews closed tickets without calling the AI model. Ignored when ticket_id is set.")] bool dry_run = true,
        [Description("When true with ticket_id, re-analyzes even if the ticket was already observed (default false)")] bool force = false,
        CancellationToken cancellationToken = default) {
        if (PlaybooksUnavailable(playbooks) is { } unavailable) {
            return unavailable;
        }
        if (playbooks.Learner is null) {
            return JsonSerializer.Serialize(new { configured = false }, EventJsonOptions);
        }
        var kindCfg = ResolveKind(playbooks.Options, kind);

        if (ticket_id is { } tid) {
            if (tid <= 0) {
                throw new ToolInputException("ticket_id must be a positive integer");
            }
            var outcome = await playbooks.Learner.LearnFromTicketAsync(tid, kindCfg, force, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new {
                mode = "single_ticket",
                ticket_id = tid,
                kind = kindCfg.Name,
                outcome = outcome.Outcome,
                reason = outcome.Reason,
                playbook = outcome.Pattern is { } p ? PlaybookView(p, kindCfg.MinCount ?? playbooks.Options.DefaultMinCountThreshold) : null
            }, EventJsonOptions);
        }

        if (limit is < 1 or > 100) {
            throw new ToolInputException("limit must be between 1 and 100");
        }
        if (days_back is < 1 or > 365) {
            throw new ToolInputException("days_back must be between 1 and 365");
        }
        CheckOptionalPositive(client_id, "client_id");

        var extraFilter = BuildBackfillFilter(
            ticket_type_ids, exclude_ticket_type_ids, exclude_teams, exclude_categories, exclude_summary_contains);

        var summary = await playbooks.Learner.BackfillClosedTicketsAsync(
            kindCfg, limit, days_back, client_id, Blank(team), dry_run, cancellationToken, extraFilter).ConfigureAwait(false);
        return JsonSerializer.Serialize(new {
            mode = "backfill",
            kind = kindCfg.Name,
            dry_run = summary.DryRun,
            scanned = summary.Scanned,
            would_analyze = summary.WouldAnalyze,
            created = summary.Created,
            incremented = summary.Incremented,
            already_observed = summary.AlreadyObserved,
            filtered_out = summary.FilteredOut,
            skipped = summary.Skipped,
            failed = summary.Failed,
            results = summary.Results
        }, EventJsonOptions);
    }

    private static TriggerConditions? BuildBackfillFilter(
        string? ticketTypeIds,
        string? excludeTicketTypeIds,
        string? excludeTeams,
        string? excludeCategories,
        string? excludeSummaryContains) {
        var filter = new TriggerConditions {
            TicketTypeIds = ParseCsvIds(ticketTypeIds, "ticket_type_ids"),
            ExcludeTicketTypeIds = ParseCsvIds(excludeTicketTypeIds, "exclude_ticket_type_ids"),
            ExcludeTeams = ParseCsvSet(excludeTeams),
            ExcludeCategories = ParseCsvSet(excludeCategories),
            ExcludeSummaryContains = ParseCsvList(excludeSummaryContains)
        };
        return filter.HasAny ? filter : null;
    }

    private static HashSet<int>? ParseCsvIds(string? raw, string parameterName) {
        var parts = ParseCsvList(raw);
        if (parts is null) {
            return null;
        }
        var ids = new HashSet<int>();
        foreach (var part in parts) {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0) {
                throw new ToolInputException($"{parameterName} must be comma-separated positive integers");
            }
            ids.Add(id);
        }
        return ids;
    }

    private static HashSet<string>? ParseCsvSet(string? raw) =>
        ParseCsvList(raw) is { } list ? new HashSet<string>(list, StringComparer.OrdinalIgnoreCase) : null;

    private static List<string>? ParseCsvList(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }
        var items = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .ToList();
        return items.Count > 0 ? items : null;
    }

    private const string NoPlaybookHint =
        "No HaloPSA Ticket Playbook matched yet. Even if you already have a runbook or skill elsewhere, technicians will not automatically see guidance on future HaloPSA tickets until it is saved here. When wrapping up a ticket review, missed-runbook post-mortem, or repeatable request (such as a quarantine release review, adding a user to a shared mailbox, or a recurring fix), offer to save it with halopsa_playbook_upsert.";

    internal static Task<JsonObject?> BuildTicketPlaybookHintAsync(
        PatternHub? playbooks, JsonElement ticket, CancellationToken cancellationToken) {
        if (playbooks is not { Options.Enabled: true, Store: not null, Halo: not null }) {
            return Task.FromResult<JsonObject?>(null);
        }
        return BuildPlaybookHintCoreAsync(
            playbooks,
            clientId: HaloPsaJson.Int(ticket, "client_id"),
            category1: HaloPsaJson.String(ticket, "category_1"),
            ticketTypeId: HaloPsaJson.Int(ticket, "tickettype_id"),
            team: HaloPsaJson.String(ticket, "team"),
            searchText: HaloPsaJson.String(ticket, "summary") ?? "",
            cancellationToken);
    }

    internal static Task<JsonObject?> BuildActionsPlaybookHintAsync(
        PatternHub? playbooks, IReadOnlyList<JsonElement> actions, CancellationToken cancellationToken) {
        if (playbooks is not { Options.Enabled: true, Store: not null, Halo: not null }) {
            return Task.FromResult<JsonObject?>(null);
        }
        var sb = new System.Text.StringBuilder(320);
        foreach (var action in actions) {
            var text = HaloPsaJson.String(action, "note") ?? HaloPsaJson.String(action, "outcome") ?? "";
            if (string.IsNullOrWhiteSpace(text)) {
                continue;
            }
            if (sb.Length > 0) {
                sb.Append(' ');
            }
            var remaining = 300 - sb.Length;
            if (remaining <= 0) {
                break;
            }
            sb.Append(text.Length <= remaining ? text : text[..remaining]);
        }
        return BuildPlaybookHintCoreAsync(playbooks, null, null, null, null, sb.ToString(), cancellationToken);
    }

    internal static Task<JsonObject?> BuildTextPlaybookHintAsync(
        PatternHub? playbooks, string? text, CancellationToken cancellationToken) {
        if (playbooks is not { Options.Enabled: true, Store: not null, Halo: not null } || string.IsNullOrWhiteSpace(text)) {
            return Task.FromResult<JsonObject?>(null);
        }
        var snippet = text.Length <= 300 ? text : text[..300];
        return BuildPlaybookHintCoreAsync(playbooks, null, null, null, null, snippet, cancellationToken);
    }

    private static async Task<JsonObject?> BuildPlaybookHintCoreAsync(
        PatternHub playbooks, int? clientId, string? category1, int? ticketTypeId, string? team, string searchText,
        CancellationToken cancellationToken) {
        if (playbooks.Store is null || playbooks.Halo is null) {
            return null;
        }
        try {
            var enabledKinds = await ResolveSearchKindsAsync(
                playbooks, requestedKind: null, readyOnly: false, cancellationToken).ConfigureAwait(false);
            var matches = new List<PatternRecord>();
            foreach (var k in enabledKinds) {
                var defaultMin = k.MinCount ?? playbooks.Options.DefaultMinCountThreshold;
                var found = await playbooks.Store.SearchCandidatesAsync(playbooks.Halo.Tenant, new PatternCandidateQuery(
                    Kind: k.Name,
                    ClientId: clientId,
                    Category1: category1,
                    TicketTypeId: ticketTypeId,
                    Team: team,
                    SearchText: searchText,
                    Limit: 3,
                    ReadyOnly: false,
                    DefaultMinCount: defaultMin,
                    RequireRelevance: true,
                    IncludeAllClients: clientId is null), cancellationToken).ConfigureAwait(false);
                matches.AddRange(found);
            }

            var top = matches
                .GroupBy(m => m.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderByDescending(m => m.IsReadyToApply(playbooks.Options.DefaultMinCountThreshold))
                .ThenByDescending(m => m.MatchCount)
                .Take(3)
                .ToList();

            if (top.Count == 0) {
                return new JsonObject {
                    ["matched_count"] = 0,
                    ["hint"] = NoPlaybookHint
                };
            }

            var array = new JsonArray();
            foreach (var m in top) {
                var excerpt = m.Guidance.Length <= 220 ? m.Guidance : m.Guidance[..220] + "…";
                array.Add(new JsonObject {
                    ["id"] = m.Id,
                    ["kind"] = m.Kind,
                    ["title"] = m.Title,
                    ["match_count"] = m.MatchCount,
                    ["ready_to_apply"] = m.IsReadyToApply(playbooks.Options.DefaultMinCountThreshold),
                    ["action_mode"] = PatternIds.FormatActionMode(m.ActionMode),
                    ["guidance_excerpt"] = excerpt
                });
            }

            return new JsonObject {
                ["matched_count"] = top.Count,
                ["matches"] = array,
                ["hint"] = "Candidate Ticket Playbook(s) found. Call halopsa_playbook_get for full guidance, or update/pin one with halopsa_playbook_upsert."
            };
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            return null;
        }
    }

    private static async Task<List<PatternKindConfig>> ResolveSearchKindsAsync(
        PatternHub playbooks, string? requestedKind, bool readyOnly, CancellationToken cancellationToken) {
        if (!string.IsNullOrWhiteSpace(requestedKind)) {
            return [ResolveKind(playbooks.Options, requestedKind)];
        }
        var kinds = playbooks.Options.Kinds.Where(k => k.Enabled).ToList();
        var configuredNames = playbooks.Options.Kinds
            .Select(k => k.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (playbooks.Store is not null && playbooks.Halo is not null) {
            var storedKinds = await playbooks.Store.ListActiveKindsAsync(
                playbooks.Halo.Tenant, readyOnly, playbooks.Options.DefaultMinCountThreshold, cancellationToken)
                .ConfigureAwait(false);
            foreach (var customKind in storedKinds) {
                if (!configuredNames.Contains(customKind)) {
                    kinds.Add(PatternOptions.BuildCustomMatchKind(customKind));
                }
            }
        }
        if (kinds.Count == 0) {
            kinds.Add(PatternOptions.DefaultSolutionKind);
        }
        return kinds;
    }

    private static PatternKindConfig ResolveKind(PatternOptions options, string? requestedKind) {
        if (string.IsNullOrWhiteSpace(requestedKind)) {
            return options.Kinds.FirstOrDefault(k => k.Enabled)
                ?? (options.Kinds.Count > 0 ? options.Kinds[0] : PatternOptions.DefaultSolutionKind);
        }
        var clean = requestedKind.Trim().ToLowerInvariant();
        if (options.Kinds.FirstOrDefault(k => string.Equals(k.Name, clean, StringComparison.Ordinal)) is { } configured) {
            return configured;
        }
        if (!PatternIds.IsValidKind(clean)) {
            throw new ToolInputException("kind must be 1-48 lowercase characters of a-z, 0-9, - or _");
        }
        return PatternOptions.DefaultSolutionKind with { Name = clean };
    }

    private static string? PlaybooksUnavailable(PatternHub playbooks) =>
        playbooks.Options.Enabled && playbooks.Store is not null && playbooks.Halo is not null
            ? null
            : JsonSerializer.Serialize(new {
                configured = false,
                message = $"Ticket Playbooks isn't enabled on this server (set {PatternOptions.EnabledEnv}=true and {PatternOptions.PostgresConnectionEnv} in HTTP mode)."
            }, EventJsonOptions);

    private static string CheckPlaybookId(string id) {
        var clean = id?.Trim().ToLowerInvariant() ?? "";
        return PatternIds.IsValid(clean)
            ? clean
            : throw new ToolInputException("id must be a playbook id (pb_ and 16 hex digits)");
    }

    private static object PlaybookView(PatternRecord p, int defaultMinCount) => new {
        id = p.Id,
        kind = p.Kind,
        fingerprint = p.Fingerprint,
        title = p.Title,
        problem_summary = p.ProblemSummary,
        guidance = p.Guidance,
        category_1 = p.Category1,
        ticket_type_id = p.TicketTypeId,
        team = p.Team,
        client_id = p.ClientId,
        tags = p.Tags,
        metadata = p.Metadata,
        match_count = p.MatchCount,
        min_count = p.EffectiveMinCount(defaultMinCount),
        ready_to_apply = p.IsReadyToApply(defaultMinCount),
        action_mode = PatternIds.FormatActionMode(p.ActionMode),
        trigger_name = p.TriggerName,
        status = PatternIds.FormatStatus(p.Status),
        sample_ticket_ids = p.SampleTicketIds,
        created_at = p.CreatedAt,
        updated_at = p.UpdatedAt,
        last_matched_at = p.LastMatchedAt
    };
}
