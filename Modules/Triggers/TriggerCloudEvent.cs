using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// Builds ID-only CloudEvents 1.0 envelopes and computes/verifies HMAC-SHA256 webhook signatures.
/// No ticket content, user names, notes or secrets are ever placed in outbound CloudEvents.
/// </summary>
internal static class TriggerCloudEvent {
    internal const string ContentType = "application/cloudevents+json";
    internal const string TimestampHeader = "X-HaloPsaMcp-Timestamp";
    internal const string SignatureHeader = "X-HaloPsaMcp-Signature";
    internal const string TriggerHeader = "X-HaloPsaMcp-Trigger";
    internal const string SignatureVersionPrefix = "v1=";

    private static readonly JsonSerializerOptions SerializerOptions = new() {
        WriteIndented = false
    };

    internal static (string CloudEventId, string JsonBody) BuildForEvent(
        AppConfig appConfig,
        string tenant,
        TriggerDefinition trigger,
        InboxDelivery delivery,
        DateTimeOffset now,
        bool manual = false) {
        var id = NewId();
        var recordType = delivery.RecordType;
        var eventSlug = NormalizeSlug(delivery.Event);
        var type = manual
            ? "com.halopsa.mcp.trigger.manual"
            : string.IsNullOrEmpty(eventSlug)
                ? $"com.halopsa.mcp.event.{recordType}"
                : $"com.halopsa.mcp.event.{recordType}.{eventSlug}";
        var subject = delivery.RecordId is { } rid and > 0
            ? $"{recordType}/{rid.ToString(CultureInfo.InvariantCulture)}"
            : recordType;

        var data = BaseData(appConfig, tenant, trigger, manual ? "manual" : "event");
        if (delivery.DeliveryId is not null) {
            data["delivery_id"] = delivery.DeliveryId;
        }
        if (delivery.Event is not null) {
            data["event"] = delivery.Event;
        }
        if (delivery.EventNumber is { } num) {
            data["event_number"] = num;
        }
        data["record_type"] = recordType;
        if (delivery.RecordId is { } recId and > 0) {
            data["record_id"] = recId;
            if (ResourceUriFor(recordType, recId) is { } uri) {
                data["resource_uri"] = uri;
            }
        }
        if (delivery.RelatedTicketIds.Count > 0) {
            data["related_ticket_ids"] = new JsonArray([.. delivery.RelatedTicketIds.Select(t => JsonValue.Create(t))]);
        }
        if (ReadWithFor(recordType) is { } readWith) {
            data["read_with"] = readWith;
        }
        data["claim_with"] = "halopsa_events_claim";
        if (recordType == "ticket") {
            data["propose_with"] = "halopsa_workflow_proposal_create";
            data["note_with"] = "halopsa_post_investigation_note";
        }

        return (id, SerializeEnvelope(appConfig, id, type, subject, now, data));
    }

    internal static (string CloudEventId, string JsonBody) BuildForSchedule(
        AppConfig appConfig,
        string tenant,
        TriggerDefinition trigger,
        DateTimeOffset scheduledAtUtc,
        bool manual = false) {
        var id = NewId();
        var type = manual ? "com.halopsa.mcp.trigger.manual" : "com.halopsa.mcp.schedule.triggered";
        var subject = $"schedule/{trigger.Name}";
        var data = BaseData(appConfig, tenant, trigger, manual ? "manual" : "schedule");
        data["schedule"] = trigger.Schedule;
        data["timezone"] = trigger.ResolvedTimeZone.Id;
        data["scheduled_at"] = scheduledAtUtc.ToString("O", CultureInfo.InvariantCulture);
        data["propose_with"] = "halopsa_workflow_proposal_create";
        data["note_with"] = "halopsa_post_investigation_note";

        return (id, SerializeEnvelope(appConfig, id, type, subject, scheduledAtUtc, data));
    }

    internal static (string Timestamp, string Signature) Sign(string secret, string jsonBody, DateTimeOffset now) {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var ts = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var payload = Encoding.UTF8.GetBytes($"{ts}.{jsonBody}");
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return (ts, SignatureVersionPrefix + Convert.ToHexStringLower(mac));
    }

    internal static bool Verify(
        string secret,
        string? timestampHeader,
        string? signatureHeader,
        string jsonBody,
        DateTimeOffset now,
        TimeSpan maxSkew) {
        if (string.IsNullOrEmpty(secret) ||
            string.IsNullOrWhiteSpace(timestampHeader) ||
            string.IsNullOrWhiteSpace(signatureHeader) ||
            !signatureHeader.StartsWith(SignatureVersionPrefix, StringComparison.Ordinal) ||
            !long.TryParse(timestampHeader.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) {
            return false;
        }
        var sentAt = DateTimeOffset.FromUnixTimeSeconds(ts);
        if ((now - sentAt).Duration() > maxSkew) {
            return false;
        }
        var expectedHex = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{ts.ToString(CultureInfo.InvariantCulture)}.{jsonBody}")));
        var presentedHex = signatureHeader[SignatureVersionPrefix.Length..].Trim().ToLowerInvariant();
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);
        var presentedBytes = Encoding.UTF8.GetBytes(presentedHex);
        return expectedBytes.Length == presentedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(expectedBytes, presentedBytes);
    }

    private static JsonObject BaseData(AppConfig appConfig, string tenant, TriggerDefinition trigger, string kind) {
        var data = new JsonObject {
            ["trigger"] = trigger.Name,
            ["kind"] = kind,
            ["tenant"] = tenant,
            ["mcp_url"] = OAuthDiscovery.ResolveMcpResourceUrl(appConfig)
        };
        if (trigger.Skill is not null) {
            data["skill"] = trigger.Skill;
        }
        if (trigger.Metadata is not null) {
            data["metadata"] = trigger.Metadata.DeepClone();
        }
        return data;
    }

    private static string SerializeEnvelope(
        AppConfig appConfig,
        string id,
        string type,
        string subject,
        DateTimeOffset time,
        JsonObject data) {
        var envelope = new JsonObject {
            ["specversion"] = "1.0",
            ["id"] = id,
            ["source"] = AppConfigRuntime.ResolvePublicBaseUrl(appConfig),
            ["type"] = type,
            ["time"] = time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["subject"] = subject,
            ["datacontenttype"] = "application/json",
            ["data"] = data
        };
        return envelope.ToJsonString(SerializerOptions);
    }

    private static string NewId() => "tr_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private static string? ResourceUriFor(string recordType, int id) => recordType switch {
        "ticket" => HaloPsaMcpResources.TicketUri(id),
        "client" => HaloPsaMcpResources.ClientUri(id),
        "asset" => HaloPsaMcpResources.AssetUri(id),
        _ => null
    };

    private static string? ReadWithFor(string recordType) => recordType switch {
        "ticket" => "halopsa_get_ticket",
        "client" => "halopsa_get_client",
        "site" => "halopsa_list_sites",
        "user" => "halopsa_get_user",
        "asset" => "halopsa_get_asset",
        "ticket_type" => "halopsa_get_ticket_type",
        _ => null
    };

    private static string NormalizeSlug(string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return "";
        }
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant()) {
            if (char.IsAsciiLetterOrDigit(c)) {
                sb.Append(c);
            } else if (sb.Length > 0 && sb[^1] != '_') {
                sb.Append('_');
            }
        }
        return sb.ToString().TrimEnd('_');
    }
}
