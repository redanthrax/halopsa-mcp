using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Patterns;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const int PatternsMaxLimit = 200;

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("List AI-categorized and custom ticket patterns stored in PostgreSQL, ordered by pinned status and match count. Also returns configured pattern kinds and thresholds.")]
    public static async Task<string> HalopsaPatternsList(
        PatternHub patterns,
        [Description("Optional kind filter (e.g. solution, dispatch, scheduling, investigation, or custom kind)")] string? kind = null,
        [Description("Optional status filter: active, pinned, disabled, or all (default all)")] string? status = null,
        [Description("Only return patterns with match_count >= min_count")] int? min_count = null,
        [Description("Optional client ID filter")] int? client_id = null,
        [Description("Optional full-text search query")] string? search = null,
        [Description("Max patterns to return (1-200, default 50)")] int limit = 50,
        CancellationToken cancellationToken = default) {
        if (PatternsUnavailable(patterns) is { } unavailable) {
            return unavailable;
        }
        if (limit is < 1 or > PatternsMaxLimit) {
            throw new ToolInputException($"limit must be 1-{PatternsMaxLimit}");
        }
        PatternStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase)) {
            if (!PatternIds.TryParseStatus(status, out var parsedStatus)) {
                throw new ToolInputException("status must be active, pinned, disabled, or all");
            }
            statusFilter = parsedStatus;
        }
        var cleanKind = Blank(kind)?.ToLowerInvariant();
        var rows = await patterns.Store!.ListAsync(patterns.Halo!.Tenant,
            new PatternQuery(cleanKind, statusFilter, min_count, client_id, Blank(search), limit), cancellationToken)
            .ConfigureAwait(false);

        return JsonSerializer.Serialize(new {
            configured = true,
            backend = patterns.Store.Backend,
            default_min_count = patterns.Options.DefaultMinCountThreshold,
            kinds = patterns.Options.Kinds.Select(k => new {
                name = k.Name,
                enabled = k.Enabled,
                description = k.Description,
                min_count = k.MinCount ?? patterns.Options.DefaultMinCountThreshold,
                default_action = PatternIds.FormatActionMode(k.DefaultAction),
                trigger_name = k.TriggerName,
                scope = PatternIds.FormatScope(k.Scope)
            }),
            count = rows.Count,
            patterns = rows.Select(p => PatternView(p, patterns.Options.DefaultMinCountThreshold))
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Get full details of one stored pattern (guidance, sample ticket IDs, match count, threshold, action mode, tags, and custom metadata).")]
    public static async Task<string> HalopsaPatternGet(
        PatternHub patterns,
        [Description("Pattern ID (pat_...)")] string id,
        CancellationToken cancellationToken = default) {
        if (PatternsUnavailable(patterns) is { } unavailable) {
            return unavailable;
        }
        var cleanId = CheckPatternId(id);
        var pattern = await patterns.Store!.GetAsync(patterns.Halo!.Tenant, cleanId, cancellationToken).ConfigureAwait(false)
            ?? throw new ToolInputException($"Pattern '{cleanId}' was not found.");
        return JsonSerializer.Serialize(new {
            pattern = PatternView(pattern, patterns.Options.DefaultMinCountThreshold)
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Create, customize, pin, or disable a stored pattern of any kind (solution, dispatch, scheduling, investigation, or custom). Allows MSPs to tune learned guidance, thresholds, action_mode (private_note | proposal | trigger | suggest_only), trigger_name, and custom JSON metadata.")]
    public static async Task<string> HalopsaPatternUpsert(
        PatternHub patterns,
        IMcpResourceNotifier? notifier,
        [Description("Pattern kind (e.g. solution, dispatch, scheduling, investigation, or custom lowercase name)")] string kind,
        [Description("Short descriptive title (max 140 chars)")] string title,
        [Description("Recurring problem or workflow summary (max 600 chars)")] string problem_summary,
        [Description("Sanitized guidance, solution steps, or playbook text (max 3000 chars)")] string guidance,
        [Description("Optional existing pattern ID (pat_...) to update")] string? id = null,
        [Description("Optional normalized fingerprint slug (auto-derived from title when omitted)")] string? fingerprint = null,
        [Description("Optional HaloPSA category_1 hint")] string? category_1 = null,
        [Description("Optional HaloPSA ticket_type_id hint")] int? ticket_type_id = null,
        [Description("Optional HaloPSA team hint")] string? team = null,
        [Description("Optional client ID to scope this pattern to one customer (omit for tenant-wide)")] int? client_id = null,
        [Description("Optional comma-separated keywords (up to 10)")] string? tags_csv = null,
        [Description("Optional JSON object with custom structured fields (e.g. {\"team\":\"Network\",\"priority_id\":2})")] string? metadata_json = null,
        [Description("Optional initial or overridden match_count (default keeps existing or 1)")] int? match_count = null,
        [Description("Optional per-pattern threshold override before auto-apply (1-1000)")] int? min_count = null,
        [Description("Action mode once threshold is reached: private_note (default), proposal, trigger, or suggest_only")] string? action_mode = null,
        [Description("Trigger name from HALOPSA_TRIGGERS_FILE when action_mode=trigger")] string? trigger_name = null,
        [Description("Pattern status: active (default), pinned (always eligible regardless of count), or disabled")] string? status = null,
        CancellationToken cancellationToken = default) {
        if (PatternsUnavailable(patterns) is { } unavailable) {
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

        var existingId = Blank(id) is { } rawId ? CheckPatternId(rawId) : null;
        var existing = existingId is not null
            ? await patterns.Store!.GetAsync(patterns.Halo!.Tenant, existingId, cancellationToken).ConfigureAwait(false)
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
            Tenant = patterns.Halo!.Tenant,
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

        var saved = await patterns.Store!.UpsertAsync(patterns.Halo.Tenant, record, cancellationToken).ConfigureAwait(false);
        if (notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.PatternsCatalogUri], cancellationToken).ConfigureAwait(false);
        }

        return JsonSerializer.Serialize(new {
            saved = true,
            pattern = PatternView(saved, patterns.Options.DefaultMinCountThreshold)
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description("Delete a stored pattern from PostgreSQL by its pattern ID (pat_...).")]
    public static async Task<string> HalopsaPatternDelete(
        PatternHub patterns,
        IMcpResourceNotifier? notifier,
        [Description("Pattern ID (pat_...) to delete")] string id,
        CancellationToken cancellationToken = default) {
        if (PatternsUnavailable(patterns) is { } unavailable) {
            return unavailable;
        }
        var cleanId = CheckPatternId(id);
        var deleted = await patterns.Store!.DeleteAsync(patterns.Halo!.Tenant, cleanId, cancellationToken).ConfigureAwait(false);
        if (deleted && notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.PatternsCatalogUri], cancellationToken).ConfigureAwait(false);
        }
        return JsonSerializer.Serialize(new { deleted, id = cleanId }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Find matching patterns for a HaloPSA ticket_id or free-text query. By default returns fast PostgreSQL full-text candidates; pass use_ai=true with ticket_id to also run AI confidence verification.")]
    public static async Task<string> HalopsaPatternMatch(
        PatternHub patterns,
        [Description("HaloPSA ticket ID to match (provide ticket_id or query)")] int? ticket_id = null,
        [Description("Free-text problem description to search (provide ticket_id or query)")] string? query = null,
        [Description("Pattern kind to search (default: first enabled kind, typically solution)")] string? kind = null,
        [Description("Include patterns still below their min_count threshold (default false)")] bool include_learning = false,
        [Description("When true with ticket_id, also ask the connected AI model to pick the best confident match (default false)")] bool use_ai = false,
        [Description("Maximum candidate patterns to return (1-25, default 10)")] int limit = 10,
        CancellationToken cancellationToken = default) {
        if (PatternsUnavailable(patterns) is { } unavailable) {
            return unavailable;
        }
        if (ticket_id is null && string.IsNullOrWhiteSpace(query)) {
            throw new ToolInputException("provide either ticket_id or query");
        }
        if (ticket_id is <= 0) {
            throw new ToolInputException("ticket_id must be a positive integer");
        }
        if (limit is < 1 or > 25) {
            throw new ToolInputException("limit must be between 1 and 25");
        }

        var kindCfg = ResolveKind(patterns.Options, kind);
        var defaultMin = kindCfg.MinCount ?? patterns.Options.DefaultMinCountThreshold;
        int? clientId = null;
        string? category1 = null;
        int? ticketTypeId = null;
        string? team = null;
        var searchText = Blank(query) ?? "";
        JsonElement? loadedTicket = null;

        if (ticket_id is { } tid) {
            loadedTicket = await patterns.Halo!.GetTicketAsync(tid, cancellationToken).ConfigureAwait(false)
                ?? throw new ToolInputException($"Ticket {tid} was not found.");
            clientId = HaloPsaJson.Int(loadedTicket.Value, "client_id");
            category1 = HaloPsaJson.String(loadedTicket.Value, "category_1");
            ticketTypeId = HaloPsaJson.Int(loadedTicket.Value, "tickettype_id");
            team = HaloPsaJson.String(loadedTicket.Value, "team");
            searchText = string.IsNullOrEmpty(searchText) ? (HaloPsaJson.String(loadedTicket.Value, "summary") ?? "") : searchText;
        }

        var candidates = await patterns.Store!.SearchCandidatesAsync(patterns.Halo!.Tenant, new PatternCandidateQuery(
            Kind: kindCfg.Name,
            ClientId: clientId,
            Category1: category1,
            TicketTypeId: ticketTypeId,
            Team: team,
            SearchText: searchText,
            Limit: limit,
            ReadyOnly: !include_learning,
            DefaultMinCount: defaultMin), cancellationToken).ConfigureAwait(false);

        PatternMatchResult? aiMatch = null;
        if (use_ai && loadedTicket is { } ticketEl && patterns.Matcher is not null) {
            aiMatch = await patterns.Matcher.MatchTicketAsync(ticketEl, kindCfg, include_learning, cancellationToken).ConfigureAwait(false);
        }

        return JsonSerializer.Serialize(new {
            kind = kindCfg.Name,
            ticket_id,
            candidate_count = candidates.Count,
            ai_match = aiMatch is null ? null : new {
                pattern_id = aiMatch.Pattern.Id,
                title = aiMatch.Pattern.Title,
                confidence = aiMatch.Confidence,
                reason = aiMatch.Reason,
                match_count = aiMatch.Pattern.MatchCount,
                guidance = aiMatch.Pattern.Guidance
            },
            candidates = candidates.Select(c => PatternView(c, defaultMin))
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Run on-demand AI pattern learning on a single ticket_id or backfill recent closed HaloPSA tickets. Defaults to dry_run=true for backfill so you can preview which tickets would be analyzed before spending model tokens.")]
    public static async Task<string> HalopsaPatternsLearn(
        PatternHub patterns,
        [Description("Specific ticket ID to learn from (omit to backfill recent closed tickets)")] int? ticket_id = null,
        [Description("Pattern kind to learn into (default: first enabled kind, typically solution)")] string? kind = null,
        [Description("Max recent closed tickets to scan during backfill (1-100, default 20)")] int limit = 20,
        [Description("How many days back to search closed tickets during backfill (1-365, default 30)")] int days_back = 30,
        [Description("Optional client ID filter for backfill")] int? client_id = null,
        [Description("Optional team filter for backfill")] string? team = null,
        [Description("When true (default for backfill), previews closed tickets without calling the AI model. Ignored when ticket_id is set.")] bool dry_run = true,
        [Description("When true with ticket_id, re-analyzes even if the ticket was already observed (default false)")] bool force = false,
        CancellationToken cancellationToken = default) {
        if (PatternsUnavailable(patterns) is { } unavailable) {
            return unavailable;
        }
        if (patterns.Learner is null) {
            return JsonSerializer.Serialize(new { configured = false }, EventJsonOptions);
        }
        var kindCfg = ResolveKind(patterns.Options, kind);

        if (ticket_id is { } tid) {
            if (tid <= 0) {
                throw new ToolInputException("ticket_id must be a positive integer");
            }
            var outcome = await patterns.Learner.LearnFromTicketAsync(tid, kindCfg, force, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new {
                mode = "single_ticket",
                ticket_id = tid,
                kind = kindCfg.Name,
                outcome = outcome.Outcome,
                reason = outcome.Reason,
                pattern = outcome.Pattern is { } p ? PatternView(p, kindCfg.MinCount ?? patterns.Options.DefaultMinCountThreshold) : null
            }, EventJsonOptions);
        }

        if (limit is < 1 or > 100) {
            throw new ToolInputException("limit must be between 1 and 100");
        }
        if (days_back is < 1 or > 365) {
            throw new ToolInputException("days_back must be between 1 and 365");
        }
        CheckOptionalPositive(client_id, "client_id");

        var summary = await patterns.Learner.BackfillClosedTicketsAsync(
            kindCfg, limit, days_back, client_id, Blank(team), dry_run, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new {
            mode = "backfill",
            kind = kindCfg.Name,
            dry_run = summary.DryRun,
            scanned = summary.Scanned,
            created = summary.Created,
            incremented = summary.Incremented,
            already_observed = summary.AlreadyObserved,
            skipped = summary.Skipped,
            failed = summary.Failed,
            results = summary.Results
        }, EventJsonOptions);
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
        // Allow ad-hoc querying of custom kinds created via halopsa_pattern_upsert even if not in HALOPSA_PATTERNS_CONFIG_FILE.
        return PatternOptions.DefaultSolutionKind with { Name = clean };
    }

    private static string? PatternsUnavailable(PatternHub patterns) =>
        patterns.Options.Enabled && patterns.Store is not null && patterns.Halo is not null
            ? null
            : JsonSerializer.Serialize(new {
                configured = false,
                message = $"AI pattern learning isn't enabled on this server (set {PatternOptions.EnabledEnv}=true and {PatternOptions.PostgresConnectionEnv} in HTTP mode)."
            }, EventJsonOptions);

    private static string CheckPatternId(string id) {
        var clean = id?.Trim().ToLowerInvariant() ?? "";
        return PatternIds.IsValid(clean)
            ? clean
            : throw new ToolInputException("id must be a pattern id (pat_ and 16 hex digits)");
    }

    private static object PatternView(PatternRecord p, int defaultMinCount) => new {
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
