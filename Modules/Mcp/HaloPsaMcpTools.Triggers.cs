using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Triggers;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("List configured outbound event and cron triggers from HALOPSA_TRIGGERS_FILE (secrets redacted, showing next scheduled run in UTC).")]
    public static string HalopsaTriggersList(
        TriggerOptions options,
        TimeProvider? clock = null) {
        if (!options.Enabled) {
            return JsonSerializer.Serialize(new {
                configured = false,
                count = 0,
                triggers = Array.Empty<object>(),
                message = $"No triggers are configured ({TriggerOptions.FileEnv} is not set, or this is desktop stdio mode)."
            }, EventJsonOptions);
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var items = options.Triggers.Select(t => new {
            name = t.Name,
            enabled = t.Enabled,
            kind = t.Kind switch {
                TriggerKind.Schedule => "schedule",
                TriggerKind.OnDemand => "on_demand",
                _ => "event"
            },
            description = t.Description,
            events = t.Events?.OrderBy(e => e).ToArray(),
            record_types = t.RecordTypes?.OrderBy(r => r, StringComparer.Ordinal).ToArray(),
            conditions = t.Conditions.HasAny ? new {
                ticket_type_ids = t.Conditions.TicketTypeIds?.OrderBy(x => x).ToArray(),
                teams = t.Conditions.Teams?.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                client_ids = t.Conditions.ClientIds?.OrderBy(x => x).ToArray(),
                status_ids = t.Conditions.StatusIds?.OrderBy(x => x).ToArray(),
                priority_ids = t.Conditions.PriorityIds?.OrderBy(x => x).ToArray(),
                categories = t.Conditions.Categories?.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                summary_contains = t.Conditions.SummaryContains
            } : null,
            schedule = t.Schedule,
            timezone = t.Kind == TriggerKind.Schedule ? t.ResolvedTimeZone.Id : null,
            next_run_utc = t.Enabled && t.ParsedSchedule is not null
                ? t.ParsedSchedule.NextOccurrence(now, t.ResolvedTimeZone)?.ToString("O")
                : null,
            target_host = $"{t.TargetUrl.Scheme}://{t.TargetUrl.Authority}{t.TargetUrl.AbsolutePath}",
            signed = t.SigningSecretEnv is not null,
            authenticated = t.AuthHeaderEnv is not null,
            skill = t.Skill,
            metadata = t.Metadata
        }).ToList();

        return JsonSerializer.Serialize(new {
            configured = true,
            count = items.Count,
            triggers = items
        }, EventJsonOptions);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Manually test or fire a configured outbound trigger. Defaults to dry_run=true (returns the CloudEvent payload and signature preview without sending HTTP). " +
                 "dry_run=false dispatches the webhook after the user confirms, where the client can ask them.")]
    public static async Task<string> HalopsaTriggerFire(
        AppConfig appConfig,
        HaloPsaConfig haloConfig,
        TriggerOptions options,
        TriggerDispatcher dispatcher,
        [Description("Name of the trigger from halopsa_triggers_list")] string name,
        [Description("Optional record ID for event triggers (e.g. a ticket ID)")] int? record_id = null,
        [Description("Optional record type for event triggers (default: ticket)")] string? record_type = null,
        [Description("Optional HaloPSA event name for event triggers (default: Manual Trigger)")] string? event_name = null,
        [Description("When true (default), previews the CloudEvent without making an outbound HTTP request")] bool dry_run = true,
        TimeProvider? clock = null,
        ApiPolicy? policy = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        if (!options.Enabled) {
            return JsonSerializer.Serialize(new {
                configured = false,
                message = $"No triggers are configured ({TriggerOptions.FileEnv} is not set, or this is desktop stdio mode)."
            }, EventJsonOptions);
        }

        var cleanName = Blank(name) ?? throw new ToolInputException("name is required");
        var trigger = options.Triggers.FirstOrDefault(t => string.Equals(t.Name, cleanName, StringComparison.Ordinal))
            ?? throw new ToolInputException($"Unknown trigger '{cleanName}'. Call halopsa_triggers_list to see configured triggers.");

        if (record_id is <= 0) {
            throw new ToolInputException("record_id must be a positive integer");
        }

        var effectiveRecordType = Blank(record_type)?.ToLowerInvariant()
            ?? trigger.RecordTypes?.FirstOrDefault()
            ?? "ticket";
        if (!EventInboxDeliveries.RecordTypes.Contains(effectiveRecordType, StringComparer.Ordinal) || effectiveRecordType == "unknown") {
            throw new ToolInputException("record_type must be one of ticket, client, site, user, asset, ticket_type");
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var tenant = HaloPsaReadCache.TenantKey(haloConfig);
        string cloudEventId;
        string jsonBody;

        if (trigger.Kind == TriggerKind.Schedule) {
            (cloudEventId, jsonBody) = TriggerCloudEvent.BuildForSchedule(appConfig, tenant, trigger, now, manual: true);
        } else {
            var delivery = new InboxDelivery(
                DedupeKey: "manual:" + now.ToUnixTimeMilliseconds(),
                DeliveryId: null,
                Event: Blank(event_name) ?? "Manual Trigger",
                EventNumber: trigger.Events?.FirstOrDefault(),
                RecordType: effectiveRecordType,
                RecordId: record_id,
                RelatedTicketIds: [],
                AgentId: null,
                Timestamp: now);
            (cloudEventId, jsonBody) = TriggerCloudEvent.BuildForEvent(appConfig, tenant, trigger, delivery, now, manual: true);
        }

        using var previewDoc = JsonDocument.Parse(jsonBody);
        var cloudeventPreview = previewDoc.RootElement.Clone();

        if (dry_run) {
            string? timestampPreview = null;
            string? signaturePreview = null;
            if (trigger.SigningSecretEnv is { } secretEnv && SecretEnv.Get(secretEnv) is { Length: > 0 } secret) {
                (timestampPreview, signaturePreview) = TriggerCloudEvent.Sign(secret, jsonBody, now);
            }
            return JsonSerializer.Serialize(new {
                dry_run = true,
                trigger = trigger.Name,
                target_url = $"{trigger.TargetUrl.Scheme}://{trigger.TargetUrl.Authority}{trigger.TargetUrl.AbsolutePath}",
                cloud_event_id = cloudEventId,
                signed = signaturePreview is not null,
                signature_header = signaturePreview is not null ? TriggerCloudEvent.SignatureHeader : null,
                timestamp = timestampPreview,
                cloudevent = cloudeventPreview
            }, EventJsonOptions);
        }

        if (McpInteractions.CanAsk(server) || policy?.Options.RequireHumanConfirmation == true) {
            var outcome = await McpInteractions.TryConfirmAsync(server, FirePrompt(trigger, cloudeventPreview), cancellationToken).ConfigureAwait(false);
            if (outcome != ElicitationOutcome.Confirmed) {
                return JsonSerializer.Serialize(new {
                    dry_run = true,
                    trigger = trigger.Name,
                    next_step = outcome switch {
                        ElicitationOutcome.Declined => "The user declined. Nothing was sent.",
                        _ when !McpInteractions.CanAsk(server) => NoHumanConfirmation,
                        _ => "Nothing was sent. The confirmation prompt couldn't be shown to the user; try again."
                    }
                }, EventJsonOptions);
            }
        }

        var deliveryResult = await dispatcher.DeliverAsync(new TriggerDispatchJob(trigger, cloudEventId, jsonBody), cancellationToken)
            .ConfigureAwait(false);

        return JsonSerializer.Serialize(new {
            dry_run = false,
            trigger = trigger.Name,
            cloud_event_id = cloudEventId,
            delivered = deliveryResult.Delivered,
            status_code = deliveryResult.StatusCode,
            attempts = deliveryResult.Attempts,
            error = deliveryResult.Error,
            cloudevent = cloudeventPreview
        }, EventJsonOptions);
    }

    private static string FirePrompt(TriggerDefinition trigger, JsonElement cloudEvent) {
        var payload = JsonNode.Parse(cloudEvent.GetRawText());
        ApiRedactor.Redact(payload);
        return $"Send HaloPSA MCP trigger '{trigger.Name}' to {trigger.TargetUrl.Authority}?\nPayload: " +
               McpInteractions.Clip(payload?.ToJsonString() ?? "{}");
    }
}
