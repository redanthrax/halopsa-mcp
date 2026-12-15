using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Triggers;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class PatternLearningTests : IDisposable {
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

    [Fact]
    public void Options_fail_closed_when_missing_postgres_or_provider_key_and_parse_example_config() {
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, null);
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(PatternOptions.PostgresConnectionEnv, null);

        var badConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [PatternOptions.EnabledEnv] = "true"
        }).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => PatternOptions.FromConfiguration(badConfig, McpHostMode.Http));
        Assert.Contains(PatternOptions.PostgresConnectionEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(WorkflowOptions.WorkflowApiKeyEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(PatternOptions.NoteOutcomeEnv, ex.Message, StringComparison.Ordinal);

        var examplePath = Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "playbooks.example.json");
        var (kinds, errors) = PatternOptions.ParseConfig(File.ReadAllText(examplePath));
        Assert.Empty(errors);
        Assert.Equal(5, kinds.Count);
        Assert.Contains(kinds, k => k.Name == "solution" && k.DefaultAction == PatternActionMode.PrivateNote);
        Assert.Contains(kinds, k => k.Name == "procedure" && k.DefaultAction == PatternActionMode.PrivateNote);
        Assert.Contains(kinds, k => k.Name == "dispatch" && k.DefaultAction == PatternActionMode.Proposal);
        Assert.Contains(kinds, k => k.Name == "scheduling" && k.DefaultAction == PatternActionMode.PrivateNote);
        Assert.Contains(kinds, k => k.Name == "investigation" && k.DefaultAction == PatternActionMode.Trigger && k.TriggerName == "playbook-investigation-runner");
    }

    [Fact]
    public async Task Proactive_session_instructions_ticket_hints_and_capture_prompt_guide_playbooks() {
        var config = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "c" }
        };

        var enabledInstructions = McpSessionInstructions.Build(config, authenticated: true, McpHostMode.Http, readOnly: false, playbooksEnabled: true);
        Assert.Contains("Ticket Playbooks (enabled)", enabledInstructions, StringComparison.Ordinal);
        Assert.Contains("halopsa_playbook_upsert", enabledInstructions, StringComparison.Ordinal);
        Assert.Contains("halopsa_list_actions", enabledInstructions, StringComparison.Ordinal);
        Assert.Contains("halopsa_add_action", enabledInstructions, StringComparison.Ordinal);
        Assert.Contains("shared mailbox", enabledInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("internal runbook", enabledInstructions, StringComparison.OrdinalIgnoreCase);

        var disabledInstructions = McpSessionInstructions.Build(config, authenticated: true, McpHostMode.Http, readOnly: false, playbooksEnabled: false);
        Assert.Contains("Ticket Playbooks (not enabled", disabledInstructions, StringComparison.Ordinal);
        Assert.Contains("HALOPSA_PLAYBOOKS_ENABLED=true", disabledInstructions, StringComparison.Ordinal);

        // capture_playbook prompt gated by playbooks toolset
        var withPlaybooks = McpToolsets.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [McpToolsets.ToolsetsEnv] = "tickets,playbooks" }).Build());
        var withoutPlaybooks = McpToolsets.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [McpToolsets.ToolsetsEnv] = "tickets" }).Build());
        Assert.True(HaloPsaMcpPrompts.IsAllowed(HaloPsaMcpPrompts.CapturePlaybookName, withPlaybooks));
        Assert.False(HaloPsaMcpPrompts.IsAllowed(HaloPsaMcpPrompts.CapturePlaybookName, withoutPlaybooks));

        // BuildTicketPlaybookHintAsync, BuildActionsPlaybookHintAsync, BuildTextPlaybookHintAsync & FormatAddActionResponse
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var store = new MemoryPatternStore(clock);
        var options = new PatternOptions {
            Enabled = true,
            Kinds = [PatternOptions.DefaultSolutionKind, new PatternKindConfig {
                Name = "procedure",
                LearnEvents = new HashSet<int> { 39 },
                MatchEvents = new HashSet<int> { 3 },
                ExtractPrompt = "Extract repeatable procedures"
            }]
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        using var halo = new PatternHalo(haloConfig, options, new SingleHttpClientFactory(new HttpClient(new StubHttpHandler())), NullLoggerFactory.Instance, null, clock);
        var hub = new PatternHub(options, store, halo, null, null);

        var mailboxTicket = JsonElement.Parse("""{"id":501,"summary":"Please add Jane to the Accounts shared mailbox","team":"Service Desk"}""");
        var emptyHint = await HaloPsaMcpTools.BuildTicketPlaybookHintAsync(hub, mailboxTicket, CancellationToken.None);
        Assert.NotNull(emptyHint);
        Assert.Equal(0, emptyHint!["matched_count"]!.GetValue<int>());
        Assert.Contains("halopsa_playbook_upsert", emptyHint["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("runbook or skill elsewhere", emptyHint["hint"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        var actions = new[] { JsonElement.Parse("""{"id":1,"note":"Released quarantined phishing email without checking SPF/DKIM"}""") };
        var emptyActionsHint = await HaloPsaMcpTools.BuildActionsPlaybookHintAsync(hub, actions, CancellationToken.None);
        Assert.NotNull(emptyActionsHint);
        Assert.Equal(0, emptyActionsHint!["matched_count"]!.GetValue<int>());

        var emptyNoteHint = await HaloPsaMcpTools.BuildTextPlaybookHintAsync(hub, "Reviewed quarantine release ticket against runbook.", CancellationToken.None);
        Assert.NotNull(emptyNoteHint);
        Assert.Equal(0, emptyNoteHint!["matched_count"]!.GetValue<int>());

        var actionResult = new AddActionResult(JsonElement.Parse("""{"id":90,"outcome":"Private Note"}"""), 1, 1, 1, false);
        var withoutHint = JsonElement.Parse(HaloPsaMcpTools.FormatAddActionResponse(actionResult, 501));
        Assert.False(withoutHint.TryGetProperty("_playbooks", out _));
        var withHint = JsonElement.Parse(HaloPsaMcpTools.FormatAddActionResponse(actionResult, 501, emptyNoteHint));
        Assert.Equal(0, withHint.GetProperty("_playbooks").GetProperty("matched_count").GetInt32());

        await store.UpsertAsync(halo.Tenant, new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = halo.Tenant,
            Kind = "procedure",
            Fingerprint = "add-user-shared-mailbox",
            Title = "Add User to Shared Mailbox",
            ProblemSummary = "Point of contact requests adding a user to an Exchange shared mailbox.",
            Guidance = "1. Verify point-of-contact approval. 2. Add Full Access & Send As in Exchange Online.",
            Status = PatternStatus.Pinned
        }, CancellationToken.None);

        var matchedHint = await HaloPsaMcpTools.BuildTicketPlaybookHintAsync(hub, mailboxTicket, CancellationToken.None);
        Assert.NotNull(matchedHint);
        Assert.Equal(1, matchedHint!["matched_count"]!.GetValue<int>());
        Assert.Equal("Add User to Shared Mailbox", matchedHint["matches"]![0]!["title"]!.GetValue<string>());

        var matchedNoteHint = await HaloPsaMcpTools.BuildTextPlaybookHintAsync(hub, "Added user to Exchange shared mailbox after POC approval.", CancellationToken.None);
        Assert.NotNull(matchedNoteHint);
        Assert.Equal(1, matchedNoteHint!["matched_count"]!.GetValue<int>());
        Assert.Equal("Add User to Shared Mailbox", matchedNoteHint["matches"]![0]!["title"]!.GetValue<string>());
    }

    [Fact]
    public void UnwrapCollectionPayload_preserves_entity_with_single_customfields_array() {
        var ticket = JsonElement.Parse("""
            {
              "id": 42,
              "summary": "Quarantine release",
              "customfields": [
                { "id": 1, "name": "CFMessageId", "value": "msg-42" }
              ]
            }
            """);

        var unwrapped = HaloPsaMcpTools.UnwrapCollectionPayload(ticket, "ticket", "tickets", "item", "result", "data", "value");
        Assert.Equal(JsonValueKind.Object, unwrapped.ValueKind);
        Assert.Equal(42, unwrapped.GetProperty("id").GetInt32());
        Assert.Equal("msg-42", unwrapped.GetProperty("customfields")[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task End_to_end_learning_reaches_threshold_and_auto_posts_private_likely_solution_note() {
        var postedActions = new List<string>();
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/auth/token", StringComparison.Ordinal)) {
                    return JsonOk("""{"access_token":"svc-tok","expires_in":3600}""");
                }
                if (path.EndsWith("/api/Agent/me", StringComparison.Ordinal)) {
                    return JsonOk("""{"id":99,"name":"Pattern Bot"}""");
                }
                if (path.StartsWith("/api/Tickets/", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    var idText = path.Split('/')[^1];
                    return JsonOk($$"""{"id":{{idText}},"summary":"VPN split tunnel DNS fails after sleep","details":"Users lose internal DNS after laptop wakes.","category_1":"Network>VPN","team":"Network","tickettype_id":1,"status_id":1,"client_id":10}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"actions":[{"id":1,"outcome":"Resolve","note":"Flushed DNS cache and restarted VPN adapter; confirmed internal DNS resolved."}]}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Post) {
                    postedActions.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                    return JsonOk("""{"id":5001}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var store = new MemoryPatternStore(clock);
        var metrics = new PatternMetrics();
        var options = new PatternOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            Model = "gpt-5",
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            DefaultMinCountThreshold = 3,
            Kinds = [PatternOptions.DefaultSolutionKind]
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        var appConfig = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "svc" }
        };
        var httpFactory = new SingleHttpClientFactory(new HttpClient(stub));
        using var halo = new PatternHalo(haloConfig, options, httpFactory, NullLoggerFactory.Instance, null, clock);

        string? learnedPatternId = null;
        var model = new ScriptedPatternModel(req => {
            var toolName = req.Tools[0].Name;
            if (toolName == PatternLearner.RecordPatternTool.Name) {
                if (learnedPatternId is null) {
                    return new WorkflowToolCall("c1", toolName, JsonElement.Parse("""
                        {
                          "decision": "create_new",
                          "fingerprint": "vpn-split-tunnel-dns-sleep",
                          "title": "VPN Split-Tunnel DNS Failure After Sleep",
                          "problem_summary": "Internal DNS resolution stops working after laptop wakes from sleep while connected to VPN.",
                          "guidance": "1. Run ipconfig /flushdns.\n2. Restart the VPN client adapter.\n3. Verify <script>nslookup</script> resolves internal host.",
                          "tags_csv": "vpn,dns,sleep"
                        }
                        """));
                }
                return new WorkflowToolCall("c2", toolName, JsonElement.Parse($$"""
                    {
                      "decision": "match_existing",
                      "existing_pattern_id": "{{learnedPatternId}}",
                      "tags_csv": "vpn,windows",
                      "reason": "Same VPN wake-from-sleep DNS issue."
                    }
                    """));
            }

            // Matcher tool
            return new WorkflowToolCall("m1", toolName, JsonElement.Parse($$"""
                {
                  "matched": true,
                  "pattern_id": "{{learnedPatternId}}",
                  "confidence": "high",
                  "reason": "Ticket describes the exact VPN split-tunnel DNS failure after sleep."
                }
                """));
        });

        var learner = new PatternLearner(store, halo, model, options, metrics, clock, NullLogger<PatternLearner>.Instance);
        using var triggerDispatcher = new TriggerDispatcher(TriggerOptions.Disabled, httpFactory, new TriggerMetrics(), clock, NullLogger<TriggerDispatcher>.Instance);
        var matcher = new PatternMatcher(
            store, halo, model, options, metrics,
            new WorkflowHub(WorkflowOptions.Disabled, null, null, null),
            TriggerOptions.Disabled, triggerDispatcher, appConfig,
            new ApiPolicy(new ApiPolicyOptions()), clock, NullLogger<PatternMatcher>.Instance);
        using var worker = new PatternWorker(store, halo, learner, matcher, options, metrics, NullLogger<PatternWorker>.Instance);

        // Ticket #101 closed -> creates pattern (count=1)
        await worker.ProcessItemAsync(new PatternWorkItem(101, 39, 5), CancellationToken.None);
        var after1 = await store.ListAsync(halo.Tenant, new PatternQuery("solution", null, null, null, null, 10), CancellationToken.None);
        Assert.Single(after1);
        learnedPatternId = after1[0].Id;
        Assert.Equal(1, after1[0].MatchCount);
        Assert.False(after1[0].IsReadyToApply(3));

        // Incoming ticket #200 while count=1 -> below threshold, NO note posted
        await worker.ProcessItemAsync(new PatternWorkItem(200, 3, 5), CancellationToken.None);
        Assert.Empty(postedActions);

        // Tickets #102 and #103 closed -> increments to count=3 (ready!)
        await worker.ProcessItemAsync(new PatternWorkItem(102, 39, 5), CancellationToken.None);
        await worker.ProcessItemAsync(new PatternWorkItem(103, 39, 5), CancellationToken.None);
        // Re-observing ticket #103 does NOT double-increment!
        await worker.ProcessItemAsync(new PatternWorkItem(103, 39, 5), CancellationToken.None);

        var after3 = await store.GetAsync(halo.Tenant, learnedPatternId, CancellationToken.None);
        Assert.NotNull(after3);
        Assert.Equal(3, after3!.MatchCount);
        Assert.Equal([101, 102, 103], after3.SampleTicketIds);
        Assert.True(after3.IsReadyToApply(3));

        // Incoming ticket #201 now matches and auto-posts HTML-encoded private non-emailing note!
        await worker.ProcessItemAsync(new PatternWorkItem(201, 3, 5), CancellationToken.None);
        Assert.Single(postedActions);
        var postedObj = JsonElement.Parse(postedActions[0])[0];
        var html = postedObj.GetProperty("note_html").GetString()!;
        Assert.Contains("Likely Solution: VPN Split-Tunnel DNS Failure After Sleep", html, StringComparison.Ordinal);
        Assert.Contains("Observed 3 times", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.True(postedObj.GetProperty("hiddenfromuser").GetBoolean());
        Assert.False(postedObj.GetProperty("sendemail").GetBoolean());

        // Re-processing ticket #201 does NOT double-post!
        await worker.ProcessItemAsync(new PatternWorkItem(201, 3, 5), CancellationToken.None);
        Assert.Single(postedActions);

        // Verify MCP playbook tools (list, get, upsert, match, delete)
        var hub = new PatternHub(options, store, halo, learner, matcher);
        var listRes = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybooksList(hub, kind: "solution"));
        Assert.Equal(1, listRes.GetProperty("count").GetInt32());

        var upserted = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookUpsert(
            hub, null, kind: "dispatch", title: "Firewall Rule Request",
            problem_summary: "Requests to open firewall ports.",
            guidance: "Route to Network team with P3 priority.",
            action_mode: "proposal", status: "pinned",
            metadata_json: """{"team":"Network","priority_id":3}"""));
        var dispatchId = upserted.GetProperty("playbook").GetProperty("id").GetString()!;
        Assert.StartsWith("pb_", dispatchId, StringComparison.Ordinal);
        Assert.True(upserted.GetProperty("playbook").GetProperty("ready_to_apply").GetBoolean());

        var matchRes = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookMatch(hub, query: "VPN DNS sleep", kind: "solution"));
        Assert.Equal(1, matchRes.GetProperty("candidate_count").GetInt32());

        var delRes = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookDelete(hub, null, dispatchId));
        Assert.True(delRes.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task Custom_kind_actions_support_proposal_and_trigger_dispatch() {
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/auth/token", StringComparison.Ordinal)) {
                    return JsonOk("""{"access_token":"svc-tok","expires_in":3600}""");
                }
                if (path.EndsWith("/api/Agent/me", StringComparison.Ordinal)) {
                    return JsonOk("""{"id":99}""");
                }
                if (path.EndsWith("/api/Tickets/800", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"id":800,"summary":"Open port 443","status_id":1}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"actions":[]}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Post) {
                    return JsonOk("""{"id":7001}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var store = new MemoryPatternStore(clock);
        var metrics = new PatternMetrics();
        var options = new PatternOptions {
            Enabled = true,
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            Kinds = [
                new PatternKindConfig {
                    Name = "dispatch",
                    LearnEvents = new HashSet<int> { 39 },
                    MatchEvents = new HashSet<int> { 3 },
                    DefaultAction = PatternActionMode.Proposal,
                    ExtractPrompt = "Extract routing"
                },
                new PatternKindConfig {
                    Name = "investigation",
                    LearnEvents = new HashSet<int> { 39 },
                    MatchEvents = new HashSet<int> { 3 },
                    DefaultAction = PatternActionMode.Trigger,
                    TriggerName = "sec-runner",
                    ExtractPrompt = "Extract checks"
                }
            ]
        };

        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        var appConfig = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "svc" }
        };
        var httpFactory = new SingleHttpClientFactory(new HttpClient(stub));
        using var halo = new PatternHalo(haloConfig, options, httpFactory, NullLoggerFactory.Instance, null, clock);

        var wfOptions = new WorkflowOptions { Enabled = false, ProposalsEnabled = true, ClientId = "svc", ClientSecret = "sec", NoteOutcomeId = 7 };
        using var wfTokens = new WorkflowTokenProvider(haloConfig, wfOptions, httpFactory, clock, NullLogger<WorkflowTokenProvider>.Instance);
        var wfHalo = new WorkflowHalo(haloConfig, wfOptions, wfTokens, httpFactory, NullLoggerFactory.Instance, null);
        var wfStore = new MemoryWorkflowStore(clock);
        var wfPolicy = new WorkflowPolicy(new ApiPolicy(new ApiPolicyOptions()), new ApiCatalogService());
        var wfProposer = new WorkflowProposer(wfStore, wfHalo, wfPolicy, wfOptions, new WorkflowMetrics(), clock, NullLogger<WorkflowProposer>.Instance);
        var wfExecutor = new WorkflowExecutor(wfStore, wfHalo, wfPolicy, wfOptions, new WorkflowMetrics(), NullLogger<WorkflowExecutor>.Instance);
        var wfHub = new WorkflowHub(wfOptions, wfStore, wfExecutor, wfHalo, wfProposer);

        var triggerDef = new TriggerDefinition {
            Name = "sec-runner",
            Kind = TriggerKind.Event,
            TargetUrl = new Uri("https://runner.example.com/events"),
            Skill = "security-review"
        };
        var triggerOptions = new TriggerOptions { Enabled = true, Triggers = [triggerDef] };
        var triggerMetrics = new TriggerMetrics();
        using var triggerDispatcher = new TriggerDispatcher(triggerOptions, httpFactory, triggerMetrics, clock, NullLogger<TriggerDispatcher>.Instance);

        var dispatchPattern = await store.UpsertAsync(halo.Tenant, new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = halo.Tenant,
            Kind = "dispatch",
            Fingerprint = "firewall-port-change",
            Title = "Firewall Port Change",
            ProblemSummary = "Firewall rule modification request.",
            Guidance = "Assign to Network team.",
            Metadata = new JsonObject { ["team"] = "Network", ["priority_id"] = 3 },
            ActionMode = PatternActionMode.Proposal,
            Status = PatternStatus.Pinned
        }, CancellationToken.None);

        var invPattern = await store.UpsertAsync(halo.Tenant, new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = halo.Tenant,
            Kind = "investigation",
            Fingerprint = "quarantine-release",
            Title = "Quarantine Release",
            ProblemSummary = "User asks to release quarantined email.",
            Guidance = "Run email header and sender checks.",
            ActionMode = PatternActionMode.Trigger,
            TriggerName = "sec-runner",
            Status = PatternStatus.Pinned
        }, CancellationToken.None);

        var matcher = new PatternMatcher(
            store, halo, new ScriptedPatternModel(_ => null), options, metrics,
            wfHub, triggerOptions, triggerDispatcher, appConfig,
            new ApiPolicy(new ApiPolicyOptions()), clock, NullLogger<PatternMatcher>.Instance);

        var ticket = JsonElement.Parse("""{"id":800,"summary":"Open port 443","status_id":1}""");

        var propOutcome = await matcher.ApplyMatchAsync(ticket, options.Kinds[0],
            new PatternMatchResult(dispatchPattern, "high", "Matches firewall rule pattern."), CancellationToken.None);
        Assert.True(propOutcome.Applied);
        Assert.NotNull(propOutcome.ProposalCode);
        Assert.StartsWith("WF-", propOutcome.ProposalCode, StringComparison.Ordinal);

        var trigOutcome = await matcher.ApplyMatchAsync(ticket, options.Kinds[1],
            new PatternMatchResult(invPattern, "high", "Matches quarantine pattern."), CancellationToken.None);
        Assert.True(trigOutcome.Applied);
        Assert.NotNull(trigOutcome.CloudEventId);
        Assert.Equal(1, triggerMetrics.Enqueued);
    }

    [Fact]
    public async Task Learner_rejects_cross_kind_existing_playbook_id() {
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/auth/token", StringComparison.OrdinalIgnoreCase)) {
                    return JsonOk("""{"access_token":"tok","expires_in":3600}""");
                }
                if (path.EndsWith("/api/Tickets/42", StringComparison.OrdinalIgnoreCase)) {
                    return JsonOk("""{"id":42,"summary":"Release quarantined email","details":"User wants spam released"}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.OrdinalIgnoreCase)) {
                    return JsonOk("""{"actions":[]}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var store = new MemoryPatternStore(clock);
        var metrics = new PatternMetrics();
        var options = new PatternOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            Model = "gpt-5",
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            Kinds = [PatternOptions.DefaultSolutionKind]
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        using var halo = new PatternHalo(haloConfig, options, new SingleHttpClientFactory(new HttpClient(stub)), NullLoggerFactory.Instance, null, clock);

        // Store an 'investigation' playbook, then attempt to learn under 'solution' with the model returning that investigation ID.
        var investigationPlaybook = await store.UpsertAsync(halo.Tenant, new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = halo.Tenant,
            Kind = "investigation",
            Fingerprint = "quarantine-release-check",
            Title = "Quarantine Release Investigation",
            ProblemSummary = "Investigate quarantined email.",
            Guidance = "Check SPF/DKIM/DMARC.",
            MatchCount = 1,
            Status = PatternStatus.Pinned
        }, CancellationToken.None);

        var model = new ScriptedPatternModel(req => new WorkflowToolCall("c1", req.Tools[0].Name, JsonElement.Parse($$"""
            {
              "decision": "match_existing",
              "existing_pattern_id": "{{investigationPlaybook.Id}}",
              "reason": "Cross-kind match attempt."
            }
            """)));

        var learner = new PatternLearner(store, halo, model, options, metrics, clock, NullLogger<PatternLearner>.Instance);
        var outcome = await learner.LearnFromTicketAsync(42, PatternOptions.DefaultSolutionKind, force: true, CancellationToken.None);

        Assert.Equal("skipped", outcome.Outcome);
        Assert.Contains("not in kind candidates", outcome.Reason, StringComparison.OrdinalIgnoreCase);
        var reloaded = await store.GetAsync(halo.Tenant, investigationPlaybook.Id, CancellationToken.None);
        Assert.Equal(1, reloaded!.MatchCount);
    }

    [Fact]
    public async Task Worker_matches_pinned_custom_kind_without_playbooks_json_and_respects_explicitly_disabled_kinds() {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 17, 0, 0, TimeSpan.Zero));
        var postedActions = new List<string>();
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/auth/token") {
                    return JsonOk("""{"access_token":"svc-tok","expires_in":3600}""");
                }
                if (req.Method == HttpMethod.Get && path == "/api/Agent/me") {
                    return JsonOk("""{"id":999}""");
                }
                if (req.Method == HttpMethod.Get && path == "/api/Tickets/501") {
                    return JsonOk("""{"id":501,"summary":"Please release quarantined email from vendor","details":"User asked to release blocked PDF.","client_id":10,"status_id":1}""");
                }
                if (req.Method == HttpMethod.Post && path == "/api/Actions") {
                    postedActions.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                    return JsonOk("""{"id":9101}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var store = new MemoryPatternStore(clock);
        var metrics = new PatternMetrics();
        var disabledDispatch = PatternOptions.DefaultSolutionKind with { Name = "dispatch", Enabled = false };
        var options = new PatternOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            Model = "gpt-5",
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            Kinds = [PatternOptions.DefaultSolutionKind, disabledDispatch]
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        var appConfig = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            PublicBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "svc" }
        };
        var httpFactory = new SingleHttpClientFactory(new HttpClient(stub));
        using var halo = new PatternHalo(haloConfig, options, httpFactory, NullLoggerFactory.Instance, null, clock);

        var hub = new PatternHub(options, store, halo, null, null);

        // Saving to a custom kind NOT listed in playbooks.json reports auto_match_active=true with no warning.
        var customUpsert = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookUpsert(
            hub, null,
            kind: "quarantine_review",
            title: "Quarantine Email Release Review",
            problem_summary: "User requests releasing a quarantined email.",
            guidance: "Check File/URL reputation and sender auth before releasing.",
            action_mode: "private_note",
            status: "pinned"));
        Assert.True(customUpsert.GetProperty("auto_match_active").GetBoolean());
        Assert.False(customUpsert.TryGetProperty("warning", out _));
        var customId = customUpsert.GetProperty("playbook").GetProperty("id").GetString()!;

        // Saving to an explicitly disabled kind reports auto_match_active=false with a clear warning.
        var disabledUpsert = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookUpsert(
            hub, null,
            kind: "dispatch",
            title: "Disabled Kind Playbook",
            problem_summary: "User requests releasing a quarantined email.",
            guidance: "Should not auto-match while dispatch is disabled.",
            action_mode: "private_note",
            status: "pinned"));
        Assert.False(disabledUpsert.GetProperty("auto_match_active").GetBoolean());
        Assert.Contains("explicitly disabled", disabledUpsert.GetProperty("warning").GetString(), StringComparison.OrdinalIgnoreCase);

        // Both halopsa_playbook_match (kind omitted) and fast ticket hints find the custom kind and skip disabled kinds.
        var matchRes = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookMatch(hub, query: "release quarantined email"));
        Assert.Equal(1, matchRes.GetProperty("candidate_count").GetInt32());
        Assert.Equal(customId, matchRes.GetProperty("playbooks")[0].GetProperty("id").GetString());

        var hint = await HaloPsaMcpTools.BuildTextPlaybookHintAsync(hub, "Please release quarantined email", CancellationToken.None);
        Assert.NotNull(hint);
        Assert.Equal(1, hint!["matched_count"]!.GetValue<int>());

        // PatternWorker matches the pinned custom kind on New Ticket Logged (event 3) and posts the private note.
        var matchedKinds = new List<string>();
        var model = new ScriptedPatternModel(req => {
            matchedKinds.Add(req.System);
            return new WorkflowToolCall("m1", req.Tools[0].Name, JsonElement.Parse($$"""
                {
                  "matched": true,
                  "pattern_id": "{{customId}}",
                  "confidence": "high",
                  "reason": "Quarantine release request matches pinned custom checklist."
                }
                """));
        });

        var learner = new PatternLearner(store, halo, model, options, metrics, clock, NullLogger<PatternLearner>.Instance);
        using var triggerDispatcher = new TriggerDispatcher(TriggerOptions.Disabled, httpFactory, new TriggerMetrics(), clock, NullLogger<TriggerDispatcher>.Instance);
        var matcher = new PatternMatcher(
            store, halo, model, options, metrics,
            new WorkflowHub(WorkflowOptions.Disabled, null, null, null),
            TriggerOptions.Disabled, triggerDispatcher, appConfig,
            new ApiPolicy(new ApiPolicyOptions()), clock, NullLogger<PatternMatcher>.Instance);
        using var worker = new PatternWorker(store, halo, learner, matcher, options, metrics, NullLogger<PatternWorker>.Instance);

        await worker.ProcessItemAsync(new PatternWorkItem(501, 3, 5), CancellationToken.None);

        Assert.Single(postedActions);
        Assert.Single(matchedKinds);
        Assert.Contains("Pattern kind: quarantine_review", matchedKinds[0], StringComparison.Ordinal);
        Assert.Contains("Quarantine Email Release Review", postedActions[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Session_instructions_direct_ai_to_call_upsert_directly_without_json_files() {
        var config = new AppConfig {
            AuthBaseUrl = "https://mcp.example.com",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "svc" }
        };
        var instructions = McpSessionInstructions.Build(config, authenticated: true, McpHostMode.Http, readOnly: false, playbooksEnabled: true);
        Assert.Contains("call halopsa_playbook_upsert directly", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do NOT hand the user raw JSON files", instructions, StringComparison.Ordinal);
        Assert.Contains("auto_match_active", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_requires_relevance_uses_or_tokens_and_handles_client_scoped_free_text_queries() {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 18, 0, 0, TimeSpan.Zero));
        var store = new MemoryPatternStore(clock);
        var options = new PatternOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            Model = "gpt-5",
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            Kinds = [PatternOptions.DefaultSolutionKind]
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        using var halo = new PatternHalo(haloConfig, options, new SingleHttpClientFactory(new HttpClient(new StubHttpHandler())), NullLoggerFactory.Instance, null, clock);
        var hub = new PatternHub(options, store, halo, null, null);

        // High-count unrelated playbook in 'solution' sharing a single generic word ('release') and matching category/team
        await HaloPsaMcpTools.HalopsaPlaybookUpsert(
            hub, null,
            kind: "solution",
            title: "Vulnerability Scanner Probe Stuck on End-of-Servicing Windows",
            problem_summary: "Scanner probe is on an end-of-servicing Windows 11 release and cannot take updates.",
            guidance: "Decommission probe and replace with supported hardware.",
            category_1: "Tool Stack",
            team: "1st Line Support",
            match_count: 15,
            status: "active");

        // Unrelated onboarding playbook sharing only the word 'portal'
        await HaloPsaMcpTools.HalopsaPlaybookUpsert(
            hub, null,
            kind: "procedure",
            title: "New user onboarding from portal request",
            problem_summary: "Client submits a portal request to create a new M365 user account.",
            guidance: "Create account and assign license.",
            match_count: 5,
            status: "active");

        // Client-scoped custom-kind pinned playbook
        var customRes = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookUpsert(
            hub, null,
            kind: "smoke_test_custom",
            title: "Smoke Test Quarantine Review",
            problem_summary: "Test playbook for verifying zero-config custom kind matching.",
            guidance: "1. Verify file/URL reputation. 2. Verify sender auth.",
            client_id: 70,
            action_mode: "private_note",
            status: "pinned"));
        var customId = customRes.GetProperty("playbook").GetProperty("id").GetString()!;

        // Unrelated ticket summary ('Terminate user: Portal Test') returns matched_count=0 despite sharing single word 'portal'!
        var unrelatedHint = await HaloPsaMcpTools.BuildTextPlaybookHintAsync(hub, "Terminate user: Portal Test", CancellationToken.None);
        Assert.NotNull(unrelatedHint);
        Assert.Equal(0, unrelatedHint!["matched_count"]!.GetValue<int>());

        // Free-text query ('quarantine release review') finds ONLY the 2-hit custom playbook and excludes the 1-hit 'Windows 11 release' playbook!
        var freeTextMatch = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookMatch(hub, query: "quarantine release review"));
        Assert.Equal(1, freeTextMatch.GetProperty("candidate_count").GetInt32());
        Assert.Equal(customId, freeTextMatch.GetProperty("playbooks")[0].GetProperty("id").GetString());

        // Explicit client_id=70 matches; explicit different client_id=99 isolates and returns 0.
        var sameClient = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookMatch(hub, query: "quarantine release review", client_id: 70));
        Assert.Equal(1, sameClient.GetProperty("candidate_count").GetInt32());

        var otherClient = JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybookMatch(hub, query: "quarantine release review", client_id: 99));
        Assert.Equal(0, otherClient.GetProperty("candidate_count").GetInt32());

        // HTML tags and stopwords are stripped cleanly when tokenizing
        var tokens = PatternSearch.ExtractTokens("<p style=\"font-size:12px\">Please release email &nbsp; from vendor@example.com</p>");
        Assert.Contains("release", tokens);
        Assert.Contains("email", tokens);
        Assert.DoesNotContain("style", tokens);
        Assert.DoesNotContain("please", tokens);
    }

    [Fact]
    public async Task Postgres_pattern_store_persists_counts_searches_and_deduplicates_when_configured() {
        var conn = Environment.GetEnvironmentVariable("HALOPSA_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(conn)) {
            return;
        }

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        using var store = new PostgresPatternStore(conn, clock);
        await store.EnsureSchemaAsync(CancellationToken.None);
        Assert.True(await store.CheckHealthAsync(CancellationToken.None));

        var tenant = "pg-test-" + Guid.NewGuid().ToString("N")[..8];
        var incoming = new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = tenant,
            Kind = "solution",
            Fingerprint = "outlook-ost-corruption",
            Title = "Outlook OST Profile Corruption",
            ProblemSummary = "Outlook fails to start or sync mail due to corrupt OST file.",
            Guidance = "Close Outlook, rename the OST file, and reopen Outlook to rebuild cache.",
            Category1 = "Email>Outlook",
            Team = "Service Desk",
            Tags = ["outlook", "ost", "sync"],
            Metadata = new JsonObject { ["estimated_minutes"] = 15 }
        };

        var (first, created1) = await store.RecordMatchAsync(tenant, incoming, 301, CancellationToken.None);
        Assert.True(created1);
        Assert.Equal(1, first.MatchCount);
        Assert.Equal([301], first.SampleTicketIds);

        var (second, created2) = await store.RecordMatchAsync(tenant, incoming, 302, CancellationToken.None);
        Assert.False(created2);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, second.MatchCount);
        Assert.Equal([301, 302], second.SampleTicketIds);

        var third = await store.IncrementMatchAsync(tenant, first.Id, 303, null, ["exchange"], CancellationToken.None);
        Assert.NotNull(third);
        Assert.Equal(3, third!.MatchCount);
        Assert.Contains("exchange", third.Tags);

        // Full-text OR search finds it even when query contains extra unmatched words (like PII/sender)
        var candidates = await store.SearchCandidatesAsync(tenant, new PatternCandidateQuery(
            Kind: "solution", ClientId: null, Category1: "Email>Outlook", TicketTypeId: null,
            Team: "Service Desk", SearchText: "Outlook corrupt OST sync unmatchedword123", Limit: 5, ReadyOnly: true, DefaultMinCount: 3), CancellationToken.None);
        Assert.Single(candidates);
        Assert.Equal(first.Id, candidates[0].Id);

        // Unrelated search returns 0 candidates (no zero-relevance leakage!)
        var unrelated = await store.SearchCandidatesAsync(tenant, new PatternCandidateQuery(
            Kind: "solution", ClientId: null, Category1: null, TicketTypeId: null,
            Team: null, SearchText: "Terminate user portal offboarding", Limit: 5, ReadyOnly: true, DefaultMinCount: 3), CancellationToken.None);
        Assert.Empty(unrelated);

        // Client-scoped custom kind is hidden when filtering another client, visible with IncludeAllClients=true or matching ClientId
        var scoped = await store.UpsertAsync(tenant, new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = tenant,
            Kind = "custom_review",
            Fingerprint = "quarantine-review",
            Title = "Quarantine Review",
            ProblemSummary = "Review quarantined email.",
            Guidance = "Check file/URL reputation.",
            ClientId = 70,
            Status = PatternStatus.Pinned
        }, CancellationToken.None);
        var freeTextAll = await store.SearchCandidatesAsync(tenant, new PatternCandidateQuery(
            Kind: "custom_review", ClientId: null, Category1: null, TicketTypeId: null,
            Team: null, SearchText: "quarantine release review", Limit: 5, ReadyOnly: true, DefaultMinCount: 3,
            RequireRelevance: true, IncludeAllClients: true), CancellationToken.None);
        Assert.Single(freeTextAll);
        Assert.Equal(scoped.Id, freeTextAll[0].Id);
        var wrongClient = await store.SearchCandidatesAsync(tenant, new PatternCandidateQuery(
            Kind: "custom_review", ClientId: 99, Category1: null, TicketTypeId: null,
            Team: null, SearchText: "quarantine release review", Limit: 5, ReadyOnly: true, DefaultMinCount: 3,
            RequireRelevance: true, IncludeAllClients: false), CancellationToken.None);
        Assert.Empty(wrongClient);
        Assert.True(await store.DeleteAsync(tenant, scoped.Id, CancellationToken.None));

        // Single-word incidental overlap ('release' in Windows 11 release) does NOT match 'quarantine release review' on Postgres 17!
        var noisyWin = await store.UpsertAsync(tenant, new PatternRecord {
            Id = PatternIds.NewId(),
            Tenant = tenant,
            Kind = "solution",
            Fingerprint = "windows-11-probe-release",
            Title = "Decommission vulnerability-scanner probe on end-of-servicing Windows",
            ProblemSummary = "Scanner probe is on an end-of-servicing Windows 11 release.",
            Guidance = "Replace hardware.",
            Category1 = "Tool Stack",
            MatchCount = 10,
            Status = PatternStatus.Active
        }, CancellationToken.None);
        var noSingleWordLeak = await store.SearchCandidatesAsync(tenant, new PatternCandidateQuery(
            Kind: "solution", ClientId: null, Category1: "Tool Stack", TicketTypeId: null,
            Team: null, SearchText: "quarantine release review", Limit: 5, ReadyOnly: true, DefaultMinCount: 3), CancellationToken.None);
        Assert.Empty(noSingleWordLeak);
        Assert.True(await store.DeleteAsync(tenant, noisyWin.Id, CancellationToken.None));

        var activeKinds = await store.ListActiveKindsAsync(tenant, readyOnly: true, defaultMinCount: 3, CancellationToken.None);
        Assert.Equal(["solution"], activeKinds);

        // Observation, application, and daily cap dedupe
        Assert.True(await store.TryRecordObservationAsync(tenant, "solution", 301, CancellationToken.None));
        Assert.False(await store.TryRecordObservationAsync(tenant, "solution", 301, CancellationToken.None));
        var observedBatch = await store.GetObservedTicketIdsAsync(tenant, "solution", [301, 302, 303], CancellationToken.None);
        Assert.Equal([301], observedBatch.Order().ToArray());
        Assert.Empty(await store.GetObservedTicketIdsAsync(tenant, "procedure", [301, 302], CancellationToken.None));
        Assert.Empty(await store.GetObservedTicketIdsAsync(tenant, "solution", [], CancellationToken.None));
        Assert.True(await store.TryRecordApplicationAsync(tenant, first.Id, 999, CancellationToken.None));
        Assert.False(await store.TryRecordApplicationAsync(tenant, first.Id, 999, CancellationToken.None));

        var day = new DateOnly(2026, 12, 14);
        Assert.True(await store.TryConsumeDailyRunAsync(tenant, day, 2, CancellationToken.None));
        Assert.True(await store.TryConsumeDailyRunAsync(tenant, day, 2, CancellationToken.None));
        Assert.False(await store.TryConsumeDailyRunAsync(tenant, day, 2, CancellationToken.None));

        Assert.True(await store.DeleteAsync(tenant, first.Id, CancellationToken.None));
        Assert.Null(await store.GetAsync(tenant, first.Id, CancellationToken.None));
    }

    [Fact]
    public void TriggerConditions_and_PatternOptions_support_exclude_filters_with_clear_mismatch_reasons() {
        var configJson = """
            {
              "kinds": [
                {
                  "name": "solution",
                  "enabled": true,
                  "learn_events": ["Closed"],
                  "match_events": ["New Ticket Logged"],
                  "default_action": "private_note",
                  "extract_prompt": "Extract repeatable fixes.",
                  "conditions": {
                    "ticket_type_ids": [1, 2],
                    "exclude_ticket_type_ids": [9],
                    "exclude_teams": ["Billing"],
                    "exclude_categories": ["Monitoring>Alert"],
                    "exclude_summary_contains": ["Alert", "Digest", "Invoice"]
                  }
                }
              ]
            }
            """;

        var (kinds, errors) = PatternOptions.ParseConfig(configJson);
        Assert.Empty(errors);
        var cond = Assert.Single(kinds).Conditions;
        Assert.True(cond.HasAny);

        var good = JsonElement.Parse("""{"id":1,"tickettype_id":1,"team":"Service Desk","category_1":"Email>Outlook","summary":"Outlook search index broken"}""");
        Assert.True(cond.Matches(good));
        Assert.Null(cond.DescribeMismatch(good));

        var wrongType = JsonElement.Parse("""{"id":2,"tickettype_id":5,"team":"Service Desk","summary":"Printer offline"}""");
        Assert.False(cond.Matches(wrongType));
        Assert.Contains("ticket_type_ids", cond.DescribeMismatch(wrongType), StringComparison.Ordinal);

        var excludedTeam = JsonElement.Parse("""{"id":3,"tickettype_id":1,"team":"billing","summary":"Update card on file"}""");
        Assert.False(cond.Matches(excludedTeam));
        Assert.Contains("exclude_teams", cond.DescribeMismatch(excludedTeam), StringComparison.Ordinal);

        var excludedCategory = JsonElement.Parse("""{"id":4,"tickettype_id":1,"team":"Service Desk","category_2":"monitoring>alert","summary":"Host disk check"}""");
        Assert.False(cond.Matches(excludedCategory));
        Assert.Contains("exclude_categories", cond.DescribeMismatch(excludedCategory), StringComparison.Ordinal);

        var excludedSummary = JsonElement.Parse("""{"id":5,"tickettype_id":2,"team":"Service Desk","summary":"Weekly Backup Digest Report"}""");
        Assert.False(cond.Matches(excludedSummary));
        Assert.Contains("exclude_summary_contains", cond.DescribeMismatch(excludedSummary), StringComparison.Ordinal);

        var (_, badErrors) = PatternOptions.ParseConfig("""
            {
              "kinds": [
                {
                  "name": "solution",
                  "extract_prompt": "Extract fixes.",
                  "conditions": {
                    "exclude_ticket_type_ids": [0],
                    "exclude_summary_contains": [""]
                  }
                }
              ]
            }
            """);
        Assert.Equal(2, badErrors.Count);
    }

    [Fact]
    public async Task Backfill_dry_run_accurately_reports_already_observed_and_filtered_tickets_and_live_run_skips_them() {
        var modelCalls = 0;
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/auth/token", StringComparison.Ordinal)) {
                    return JsonOk("""{"access_token":"svc-tok","expires_in":3600}""");
                }
                if (path.EndsWith("/api/Tickets", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""
                        {
                          "tickets": [
                            {"id":101,"summary":"VPN DNS fails after sleep","tickettype_id":1,"category_1":"Network>VPN","team":"Service Desk"},
                            {"id":102,"summary":"Daily Backup Digest","tickettype_id":1,"category_1":"Monitoring","team":"Service Desk"},
                            {"id":103,"summary":"Invoice overdue notice","tickettype_id":4,"category_1":"Billing","team":"Accounts"},
                            {"id":104,"summary":"Automated disk space warning","tickettype_id":5,"category_1":"Alert","team":"NOC"},
                            {"id":105,"summary":"Shared mailbox automapping stuck","tickettype_id":1,"category_1":"Email>M365","team":"Service Desk"}
                          ]
                        }
                        """);
                }
                if (path.EndsWith("/api/Tickets/105", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"id":105,"summary":"Shared mailbox automapping stuck","details":"User still sees removed shared mailbox.","tickettype_id":1,"category_1":"Email>M365","team":"Service Desk","status_id":9,"client_id":10}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"actions":[{"id":1,"outcome":"Resolve","note":"Removed FullAccess with AutoMapping:$false and re-added without automapping."}]}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
        var store = new MemoryPatternStore(clock);
        var metrics = new PatternMetrics();
        var solutionKind = PatternOptions.DefaultSolutionKind with {
            Conditions = new TriggerConditions {
                ExcludeSummaryContains = ["Digest"]
            }
        };
        var options = new PatternOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            Model = "gpt-5",
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            DefaultMinCountThreshold = 3,
            Kinds = [solutionKind]
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        using var halo = new PatternHalo(haloConfig, options, new SingleHttpClientFactory(new HttpClient(stub)), NullLoggerFactory.Instance, null, clock);

        // Pre-record ticket 101 as already observed via live auto-learning on close
        Assert.True(await store.TryRecordObservationAsync(halo.Tenant, "solution", 101, CancellationToken.None));

        var model = new ScriptedPatternModel(req => {
            modelCalls++;
            return new WorkflowToolCall("c1", PatternLearner.RecordPatternTool.Name, JsonElement.Parse("""
                {
                  "decision": "create_new",
                  "fingerprint": "shared-mailbox-automapping-stuck",
                  "title": "Shared Mailbox Automapping Stuck in Outlook",
                  "problem_summary": "Removed shared mailbox still appears in Outlook due to Exchange AutoMapping.",
                  "guidance": "Remove FullAccess permission and re-add with -AutoMapping:$false.",
                  "tags_csv": "exchange,mailbox,outlook"
                }
                """));
        });

        var learner = new PatternLearner(store, halo, model, options, metrics, clock, NullLogger<PatternLearner>.Instance);
        var hub = new PatternHub(options, store, halo, learner, null);

        // Dry run with ad-hoc exclusion filters: 101 already observed, 102 filtered by kind (Digest),
        // 103 filtered by exclude_categories (Billing), 104 filtered by exclude_ticket_type_ids (5), 105 would_analyze
        var dryJson = await HaloPsaMcpTools.HalopsaPlaybooksLearn(
            hub,
            kind: "solution",
            exclude_ticket_type_ids: "5",
            exclude_categories: "Billing",
            dry_run: true);
        using (var doc = JsonDocument.Parse(dryJson)) {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("dry_run").GetBoolean());
            Assert.Equal(5, root.GetProperty("scanned").GetInt32());
            Assert.Equal(1, root.GetProperty("already_observed").GetInt32());
            Assert.Equal(3, root.GetProperty("filtered_out").GetInt32());
            Assert.Equal(3, root.GetProperty("skipped").GetInt32());
            Assert.Equal(1, root.GetProperty("would_analyze").GetInt32());
            Assert.Equal(0, modelCalls);

            var rows = root.GetProperty("results").EnumerateArray().ToList();
            Assert.Equal("already_observed", rows[0].GetProperty("status").GetString());
            Assert.Equal(1, rows[0].GetProperty("ticket_type_id").GetInt32());
            Assert.Equal("filtered_out", rows[1].GetProperty("status").GetString());
            Assert.Contains("exclude_summary_contains", rows[1].GetProperty("reason").GetString(), StringComparison.Ordinal);
            Assert.Equal("filtered_out", rows[2].GetProperty("status").GetString());
            Assert.Contains("exclude_categories", rows[2].GetProperty("reason").GetString(), StringComparison.Ordinal);
            Assert.Equal("filtered_out", rows[3].GetProperty("status").GetString());
            Assert.Contains("exclude_ticket_type_ids", rows[3].GetProperty("reason").GetString(), StringComparison.Ordinal);
            Assert.Equal("would_analyze", rows[4].GetProperty("status").GetString());
            Assert.Equal("Email>M365", rows[4].GetProperty("category_1").GetString());
            Assert.Equal("Service Desk", rows[4].GetProperty("team").GetString());
        }

        // Live backfill with same filters only invokes the AI model once (for ticket 105)
        var liveJson = await HaloPsaMcpTools.HalopsaPlaybooksLearn(
            hub,
            kind: "solution",
            exclude_ticket_type_ids: "5",
            exclude_categories: "Billing",
            dry_run: false);
        using (var doc = JsonDocument.Parse(liveJson)) {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("dry_run").GetBoolean());
            Assert.Equal(5, root.GetProperty("scanned").GetInt32());
            Assert.Equal(1, root.GetProperty("already_observed").GetInt32());
            Assert.Equal(3, root.GetProperty("filtered_out").GetInt32());
            Assert.Equal(1, root.GetProperty("created").GetInt32());
            Assert.Equal(1, modelCalls);
        }

        // Invalid CSV ticket type ID is rejected cleanly
        await Assert.ThrowsAsync<HaloPsaMcp.Modules.HaloPsa.Services.ToolInputException>(() =>
            HaloPsaMcpTools.HalopsaPlaybooksLearn(hub, exclude_ticket_type_ids: "abc", dry_run: true));
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class ScriptedPatternModel(Func<WorkflowModelRequest, WorkflowToolCall?> handler) : IWorkflowModelClient {
        public Task<WorkflowModelResponse> CreateAsync(WorkflowModelRequest request, CancellationToken cancellationToken) {
            var call = handler(request);
            var calls = call is null ? Array.Empty<WorkflowToolCall>() : [call];
            return Task.FromResult(new WorkflowModelResponse(
                calls.Length > 0 ? "tool_use" : "end_turn",
                calls,
                new object(),
                new WorkflowUsage(100, 50, 0, 0)));
        }
    }
}
