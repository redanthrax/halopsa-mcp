using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Triggers;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class TriggerRouterTests : IDisposable {
    private readonly Dictionary<string, string?> _priorEnv = [];

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() {
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Theory]
    [InlineData("*/15 * * * *", 2026, 12, 14, 8, 30, true)]
    [InlineData("*/15 * * * *", 2026, 12, 14, 8, 31, false)]
    [InlineData("0 8 * * 1-5", 2026, 12, 14, 8, 0, true)]   // Monday
    [InlineData("0 8 * * 1-5", 2026, 12, 13, 8, 0, false)]  // Sunday
    [InlineData("30 7 * * SUN", 2026, 12, 13, 7, 30, true)]
    [InlineData("30 7 * * 7", 2026, 12, 13, 7, 30, true)]   // 7 == Sunday
    [InlineData("0 9 15 DEC *", 2026, 12, 15, 9, 0, true)]
    public void CronSchedule_matches_expected_local_minutes(
        string expr, int year, int month, int day, int hour, int minute, bool expected) {
        Assert.True(CronSchedule.TryParse(expr, out var schedule, out var error), error);
        Assert.Equal(expected, schedule!.Matches(new DateTime(year, month, day, hour, minute, 0)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("* * *")]
    [InlineData("60 * * * *")]
    [InlineData("* 24 * * *")]
    [InlineData("*/0 * * * *")]
    [InlineData("5-2 * * * *")]
    public void CronSchedule_rejects_invalid_expressions(string expr) {
        Assert.False(CronSchedule.TryParse(expr, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void CronSchedule_computes_next_occurrence_in_configured_timezone() {
        Assert.True(CronSchedule.TryParse("0 8 * * 1-5", out var schedule, out _));
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // Sunday 2026-12-13 20:00 UTC (12:00 PST) -> next weekday 08:00 PST is Monday 2026-12-14 16:00 UTC
        var next = schedule!.NextOccurrence(new DateTimeOffset(2026, 12, 13, 20, 0, 0, TimeSpan.Zero), la);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public async Task Example_triggers_file_parses_cleanly() {
        var path = Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "triggers.example.json");
        var json = await File.ReadAllTextAsync(path);
        var (triggers, errors) = TriggerOptions.Parse(json, validateSecrets: false);
        Assert.Empty(errors);
        Assert.Equal(4, triggers.Count);
        Assert.Contains(triggers, t => t.Name == "quarantine-release-review" && t.Kind == TriggerKind.Event);
        Assert.Contains(triggers, t => t.Name == "morning-dispatch-brief" && t.Kind == TriggerKind.Schedule);
        Assert.Contains(triggers, t => t.Name == "playbook-investigation-runner" && t.Kind == TriggerKind.OnDemand);
    }

    [Fact]
    public async Task On_demand_trigger_does_not_fire_on_raw_webhooks_or_cron_ticks_and_rejects_mixed_modes() {
        const string badJson = """
            {
              "triggers": [
                {
                  "name": "bad-ondemand",
                  "on_demand": true,
                  "events": ["New Ticket Logged"],
                  "target_url": "https://runner.example.com/hook"
                }
              ]
            }
            """;
        var (_, badErrors) = TriggerOptions.Parse(badJson);
        Assert.NotEmpty(badErrors);

        const string validJson = """
            {
              "triggers": [
                {
                  "name": "pattern-only",
                  "on_demand": true,
                  "target_url": "https://runner.example.com/patterns",
                  "skill": "quarantine-review"
                }
              ]
            }
            """;
        var (triggers, errors) = TriggerOptions.Parse(validJson);
        Assert.Empty(errors);
        Assert.Single(triggers);
        Assert.Equal(TriggerKind.OnDemand, triggers[0].Kind);

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var options = new TriggerOptions { Enabled = true, Triggers = triggers };
        var appConfig = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "c" }
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "c" };
        var factory = new SingleHttpClientFactory(new HttpClient(new StubHttpHandler()));
        var metrics = new TriggerMetrics();
        var dedupe = new MemoryTriggerDedupeStore(clock);
        using var ticketReader = new TriggerTicketReader(haloConfig, options, factory, clock);
        using var dispatcher = new TriggerDispatcher(options, factory, metrics, clock, NullLogger<TriggerDispatcher>.Instance);
        var router = new TriggerEventRouter(appConfig, options, dispatcher, dedupe, ticketReader, metrics, clock, NullLogger<TriggerEventRouter>.Instance);
        using var scheduler = new TriggerSchedulerService(appConfig, haloConfig, options, dedupe, dispatcher, metrics, clock, NullLogger<TriggerSchedulerService>.Instance);

        var delivery = new InboxDelivery("id:d1", "d1", "New Ticket Logged", 3, "ticket", 42, [], null, clock.GetUtcNow());
        Assert.Equal(0, await router.RouteAsync("tenant.halopsa.example", [delivery], CancellationToken.None));
        Assert.Equal(0, await scheduler.EvaluateTickAsync(clock.GetUtcNow(), CancellationToken.None));

        var list = JsonElement.Parse(HaloPsaMcpTools.HalopsaTriggersList(options, clock));
        Assert.Equal("on_demand", list.GetProperty("triggers")[0].GetProperty("kind").GetString());

        var preview = JsonElement.Parse(await HaloPsaMcpTools.HalopsaTriggerFire(
            appConfig, haloConfig, options, dispatcher, "pattern-only", record_id: 42, dry_run: true, clock: clock));
        Assert.True(preview.GetProperty("dry_run").GetBoolean());
        Assert.Equal("quarantine-review", preview.GetProperty("cloudevent").GetProperty("data").GetProperty("skill").GetString());
    }

    [Fact]
    public void TriggerOptions_rejects_mixed_event_and_schedule_or_insecure_target_url() {
        const string badJson = """
            {
              "triggers": [
                {
                  "name": "mixed",
                  "events": ["New Ticket"],
                  "schedule": "0 8 * * *",
                  "target_url": "http://runner.example.com/hook"
                }
              ]
            }
            """;
        var (_, errors) = TriggerOptions.Parse(badJson);
        Assert.Contains(errors, e => e.Contains("not both", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("https", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CloudEvent_hmac_signature_verifies_valid_and_rejects_tampered_or_stale() {
        var now = new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero);
        const string secret = "test-signing-secret";
        const string body = """{"specversion":"1.0","id":"tr_1234567890abcdef"}""";

        var (ts, sig) = TriggerCloudEvent.Sign(secret, body, now);
        Assert.StartsWith("v1=", sig, StringComparison.Ordinal);
        Assert.True(TriggerCloudEvent.Verify(secret, ts, sig, body, now.AddSeconds(30), TimeSpan.FromMinutes(5)));
        Assert.False(TriggerCloudEvent.Verify(secret, ts, sig, body + " ", now, TimeSpan.FromMinutes(5)));
        Assert.False(TriggerCloudEvent.Verify("wrong-secret", ts, sig, body, now, TimeSpan.FromMinutes(5)));
        Assert.False(TriggerCloudEvent.Verify(secret, ts, sig, body, now.AddMinutes(10), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Dispatcher_signs_authenticates_and_retries_transient_503_but_not_400() {
        SetEnv("TEST_TRIGGER_SIGN_SECRET", "my-hmac-secret");
        SetEnv("TEST_TRIGGER_AUTH", "Bearer runner-api-token");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var attempts = 0;
        string? receivedSig = null;
        string? receivedTs = null;
        string? receivedAuth = null;
        string? receivedBody = null;

        var stub = new StubHttpHandler {
            Responder = req => {
                attempts++;
                receivedSig = req.Headers.TryGetValues(TriggerCloudEvent.SignatureHeader, out var s) ? s.FirstOrDefault() : null;
                receivedTs = req.Headers.TryGetValues(TriggerCloudEvent.TimestampHeader, out var t) ? t.FirstOrDefault() : null;
                receivedAuth = req.Headers.TryGetValues("Authorization", out var a) ? a.FirstOrDefault() : null;
                receivedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(attempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted);
            }
        };

        var trigger = new TriggerDefinition {
            Name = "test-hook",
            Kind = TriggerKind.Event,
            TargetUrl = new Uri("https://runner.example.com/events"),
            SigningSecretEnv = "TEST_TRIGGER_SIGN_SECRET",
            AuthHeaderEnv = "TEST_TRIGGER_AUTH",
            Skill = "quarantine-review"
        };
        var options = new TriggerOptions { Enabled = true, Triggers = [trigger], MaxRetries = 2 };
        var metrics = new TriggerMetrics();
        using var dispatcher = new TriggerDispatcher(options, new SingleHttpClientFactory(new HttpClient(stub)), metrics, clock, NullLogger<TriggerDispatcher>.Instance);

        var job = new TriggerDispatchJob(trigger, "tr_0123456789abcdef", """{"specversion":"1.0","id":"tr_0123456789abcdef"}""");
        var deliverTask = dispatcher.DeliverAsync(job, CancellationToken.None);
        // Advance fake clock past first retry delay (250ms)
        await Task.Delay(20);
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await deliverTask;

        Assert.True(result.Delivered);
        Assert.Equal(202, result.StatusCode);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(1, metrics.Retries);
        Assert.Equal(1, metrics.Delivered);
        Assert.Equal("Bearer runner-api-token", receivedAuth);
        Assert.True(TriggerCloudEvent.Verify("my-hmac-secret", receivedTs, receivedSig, receivedBody!, clock.GetUtcNow(), TimeSpan.FromMinutes(5)));

        // Verify 400 is NOT retried
        var badAttempts = 0;
        var badStub = new StubHttpHandler {
            Responder = _ => {
                badAttempts++;
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        };
        using var badDispatcher = new TriggerDispatcher(options, new SingleHttpClientFactory(new HttpClient(badStub)), new TriggerMetrics(), clock, NullLogger<TriggerDispatcher>.Instance);
        var badResult = await badDispatcher.DeliverAsync(job, CancellationToken.None);
        Assert.False(badResult.Delivered);
        Assert.Equal(400, badResult.StatusCode);
        Assert.Equal(1, badResult.Attempts);
        Assert.Equal(1, badAttempts);
    }

    [Fact]
    public async Task Event_router_checks_fresh_ticket_conditions_and_deduplicates_deliveries() {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var haloStub = new StubHttpHandler {
            Responder = req => {
                if (req.RequestUri!.AbsolutePath.EndsWith("/auth/token", StringComparison.Ordinal)) {
                    return new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new StringContent("""{"access_token":"svc-tok","expires_in":3600}""", Encoding.UTF8, "application/json")
                    };
                }
                if (req.RequestUri.AbsolutePath.EndsWith("/api/Tickets/42", StringComparison.Ordinal)) {
                    return new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new StringContent("""{"id":42,"summary":"Quarantine release request for invoice.pdf","team":"Security","category_1":"Security>Email"}""", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"id":99,"summary":"Printer jam","team":"Service Desk"}""", Encoding.UTF8, "application/json")
                };
            }
        };

        var trigger = new TriggerDefinition {
            Name = "quarantine-watch",
            Kind = TriggerKind.Event,
            Events = new HashSet<int> { 3 },
            RecordTypes = new HashSet<string>(["ticket"], StringComparer.Ordinal),
            Conditions = new TriggerConditions {
                Teams = new HashSet<string>(["Security"], StringComparer.OrdinalIgnoreCase),
                Categories = new HashSet<string>(["Security>Email"], StringComparer.OrdinalIgnoreCase),
                SummaryContains = ["quarantine"]
            },
            TargetUrl = new Uri("https://runner.example.com/events"),
            Skill = "quarantine-investigation"
        };
        var options = new TriggerOptions {
            Enabled = true,
            Triggers = [trigger],
            HaloClientId = "svc-id",
            HaloClientSecret = "svc-sec"
        };
        var appConfig = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "c" }
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "c" };
        var factory = new SingleHttpClientFactory(new HttpClient(haloStub));
        var metrics = new TriggerMetrics();
        using var ticketReader = new TriggerTicketReader(haloConfig, options, factory, clock);
        using var dispatcher = new TriggerDispatcher(options, factory, metrics, clock, NullLogger<TriggerDispatcher>.Instance);
        var dedupe = new MemoryTriggerDedupeStore(clock);
        var router = new TriggerEventRouter(appConfig, options, dispatcher, dedupe, ticketReader, metrics, clock, NullLogger<TriggerEventRouter>.Instance);

        var matchingDelivery = new InboxDelivery("id:d1", "d1", "New Ticket", 3, "ticket", 42, [], null, clock.GetUtcNow());
        var nonMatchingDelivery = new InboxDelivery("id:d2", "d2", "New Ticket", 3, "ticket", 99, [], null, clock.GetUtcNow());

        Assert.Equal(1, await router.RouteAsync("tenant.halopsa.example", [matchingDelivery, nonMatchingDelivery], CancellationToken.None));
        // Duplicate delivery is suppressed
        Assert.Equal(0, await router.RouteAsync("tenant.halopsa.example", [matchingDelivery], CancellationToken.None));
        Assert.Equal(1, metrics.Matched);
        Assert.Equal(1, metrics.Enqueued);
    }

    [Fact]
    public async Task Scheduler_deduplicates_cron_ticks_and_trigger_tools_preview_and_fire() {
        SetEnv("TEST_CRON_SIGN", "cron-secret");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero)); // Mon 08:00 America/Los_Angeles
        Assert.True(CronSchedule.TryParse("0 8 * * 1-5", out var parsed, out _));
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

        var trigger = new TriggerDefinition {
            Name = "morning-dispatch",
            Kind = TriggerKind.Schedule,
            Schedule = "0 8 * * 1-5",
            ParsedSchedule = parsed,
            TimezoneId = "America/Los_Angeles",
            ResolvedTimeZone = la,
            TargetUrl = new Uri("https://runner.example.com/cron"),
            SigningSecretEnv = "TEST_CRON_SIGN",
            Skill = "morning-dispatch-review"
        };
        var options = new TriggerOptions { Enabled = true, Triggers = [trigger] };
        var appConfig = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "c" }
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "c" };
        var deliveredCount = 0;
        var stub = new StubHttpHandler {
            Responder = _ => {
                deliveredCount++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        };
        var metrics = new TriggerMetrics();
        using var dispatcher = new TriggerDispatcher(options, new SingleHttpClientFactory(new HttpClient(stub)), metrics, clock, NullLogger<TriggerDispatcher>.Instance);
        var dedupe = new MemoryTriggerDedupeStore(clock);
        using var scheduler = new TriggerSchedulerService(appConfig, haloConfig, options, dedupe, dispatcher, metrics, clock, NullLogger<TriggerSchedulerService>.Instance);

        Assert.Equal(1, await scheduler.EvaluateTickAsync(clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal(0, await scheduler.EvaluateTickAsync(clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal(1, metrics.CronTicks);

        // halopsa_triggers_list
        var listJson = JsonElement.Parse(HaloPsaMcpTools.HalopsaTriggersList(options, clock));
        Assert.True(listJson.GetProperty("configured").GetBoolean());
        Assert.Equal(1, listJson.GetProperty("count").GetInt32());
        Assert.True(listJson.GetProperty("triggers")[0].GetProperty("signed").GetBoolean());

        // halopsa_trigger_fire dry_run=true does NOT call HTTP
        var dryJson = JsonElement.Parse(await HaloPsaMcpTools.HalopsaTriggerFire(
            appConfig, haloConfig, options, dispatcher, "morning-dispatch", dry_run: true, clock: clock));
        Assert.True(dryJson.GetProperty("dry_run").GetBoolean());
        Assert.True(dryJson.GetProperty("signed").GetBoolean());
        Assert.Equal("com.halopsa.mcp.trigger.manual", dryJson.GetProperty("cloudevent").GetProperty("type").GetString());
        Assert.Equal(0, deliveredCount);

        // halopsa_trigger_fire dry_run=false dispatches HTTP
        var liveJson = JsonElement.Parse(await HaloPsaMcpTools.HalopsaTriggerFire(
            appConfig, haloConfig, options, dispatcher, "morning-dispatch", dry_run: false, clock: clock));
        Assert.False(liveJson.GetProperty("dry_run").GetBoolean());
        Assert.True(liveJson.GetProperty("delivered").GetBoolean());
        Assert.Equal(1, deliveredCount);
    }

    private sealed record FireKit(AppConfig App, HaloPsaConfig Halo, TriggerOptions Options, TriggerDispatcher Dispatcher, Func<int> Delivered);

    private static FireKit Fire() {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        Assert.True(CronSchedule.TryParse("0 8 * * 1-5", out var parsed, out _));
        var trigger = new TriggerDefinition {
            Name = "morning-dispatch",
            Kind = TriggerKind.Schedule,
            Schedule = "0 8 * * 1-5",
            ParsedSchedule = parsed,
            TimezoneId = "UTC",
            ResolvedTimeZone = TimeZoneInfo.Utc,
            TargetUrl = new Uri("https://runner.example.com/cron"),
            Skill = "morning-dispatch-review"
        };
        var options = new TriggerOptions { Enabled = true, Triggers = [trigger] };
        var delivered = 0;
        var stub = new StubHttpHandler {
            Responder = _ => {
                delivered++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        };
        var dispatcher = new TriggerDispatcher(options, new SingleHttpClientFactory(new HttpClient(stub)), new TriggerMetrics(), clock,
            NullLogger<TriggerDispatcher>.Instance);
        var app = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "c" }
        };
        return new FireKit(app, new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "c" }, options, dispatcher, () => delivered);
    }

    [Fact]
    public async Task Firing_a_trigger_asks_the_user_and_sends_only_on_confirm() {
        var kit = Fire();
        using var _ = kit.Dispatcher;
        await using var user = await ElicitingMcpClient.StartAsync(false, true);

        var declined = JsonElement.Parse(await user.RunAsync((server, ct) => HaloPsaMcpTools.HalopsaTriggerFire(
            kit.App, kit.Halo, kit.Options, kit.Dispatcher, "morning-dispatch", dry_run: false, server: server, cancellationToken: ct)));
        Assert.Equal(0, kit.Delivered());
        var sent = JsonElement.Parse(await user.RunAsync((server, ct) => HaloPsaMcpTools.HalopsaTriggerFire(
            kit.App, kit.Halo, kit.Options, kit.Dispatcher, "morning-dispatch", dry_run: false, server: server, cancellationToken: ct)));

        Assert.True(declined.GetProperty("dry_run").GetBoolean());
        Assert.Contains("declined", declined.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.True(sent.GetProperty("delivered").GetBoolean());
        Assert.Equal(1, kit.Delivered());
        var prompt = user.Prompts.First();
        Assert.Contains("morning-dispatch", prompt, StringComparison.Ordinal);
        Assert.Contains("runner.example.com", prompt, StringComparison.Ordinal);
        Assert.Contains("morning-dispatch-review", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Required_human_confirmation_refuses_to_fire_when_the_client_cannot_ask() {
        var kit = Fire();
        using var _ = kit.Dispatcher;
        var policy = new ApiPolicy(new ApiPolicyOptions { RequireHumanConfirmation = true });

        var refused = JsonElement.Parse(await HaloPsaMcpTools.HalopsaTriggerFire(
            kit.App, kit.Halo, kit.Options, kit.Dispatcher, "morning-dispatch", dry_run: false, policy: policy));
        var preview = JsonElement.Parse(await HaloPsaMcpTools.HalopsaTriggerFire(
            kit.App, kit.Halo, kit.Options, kit.Dispatcher, "morning-dispatch", dry_run: true, policy: policy));

        Assert.Contains("requires a person to confirm", refused.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.True(preview.GetProperty("dry_run").GetBoolean());
        Assert.Equal(0, kit.Delivered());
    }
}
