using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging;

namespace HaloPsaMcp.Tests;

internal sealed record HaloRequest(string Method, string Path, string Query, string? Body, string? Authorization);

internal sealed class FakeHalo : HttpMessageHandler {
    internal const int ServiceAgentId = 900;

    private readonly Lock _gate = new();
    private int _nextAction = 1000;
    private int _tokens;

    public ConcurrentQueue<HaloRequest> Requests { get; } = new();
    public Dictionary<int, JsonObject> Tickets { get; } = [];
    public List<JsonObject> Actions { get; } = [];
    public int TokenLifetimeSeconds { get; set; } = 3600;
    public HashSet<string> RejectedTokens { get; } = new(StringComparer.Ordinal);
    public HttpStatusCode? AgentMeStatus { get; set; }
    public HttpStatusCode? FailPath { get; set; }
    public string? FailPathPrefix { get; set; }
    public int TokenRequests => _tokens;

    public Dictionary<int, string[]> Categories { get; } = new() {
        [1] = ["Hardware", "Hardware>Printer", "Hardware>Laptop", "Software>Email", "Network"],
        [2] = ["Fixed", "Workaround", "No fault found"]
    };

    public List<string> Teams { get; } = ["Service Desk", "Hardware", "Network", "Escalations"];
    public Dictionary<int, JsonObject> KbArticles { get; } = new() {
        [101] = new JsonObject { ["id"] = 101, ["name"] = "Fix Printer Jam", ["description"] = "Open tray 2, clear paper, and reset.", ["resolution"] = "Power cycle the printer." }
    };

    public JsonObject AddTicket(int id, int ticketTypeId = 1, int statusId = 1, int clientId = 10, string team = "Service Desk", string summary = "Printer jammed") {
        var ticket = new JsonObject {
            ["id"] = id, ["summary"] = summary, ["details"] = "The printer on floor 2 is jammed.", ["tickettype_id"] = ticketTypeId,
            ["status_id"] = statusId, ["client_id"] = clientId, ["user_id"] = 20, ["team"] = team, ["priority_id"] = 4
        };
        lock (_gate) {
            Tickets[id] = ticket;
        }
        return ticket;
    }

    public JsonObject AddAction(int ticketId, int agentId, string note, bool hidden = true, string? application = null) {
        lock (_gate) {
            var action = new JsonObject {
                ["id"] = ++_nextAction, ["ticket_id"] = ticketId, ["who_agentid"] = agentId, ["note"] = note, ["hiddenfromuser"] = hidden
            };
            if (application is not null) {
                action["actionby_application_id"] = application;
            }
            Actions.Add(action);
            return action;
        }
    }

    public IEnumerable<HaloRequest> Posts(string path) => Requests.Where(r => r.Method == "POST" && r.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var path = request.RequestUri!.AbsolutePath;
        var auth = request.Headers.Authorization?.ToString();
        Requests.Enqueue(new HaloRequest(request.Method.Method, path, request.RequestUri.Query, body, auth));
        if (path == "/auth/token") {
            var n = Interlocked.Increment(ref _tokens);
            return Json(new JsonObject { ["access_token"] = "cc-token-" + n.ToString(CultureInfo.InvariantCulture), ["expires_in"] = TokenLifetimeSeconds });
        }
        if (auth is not null && RejectedTokens.Contains(auth["Bearer ".Length..])) {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
        if (FailPathPrefix is { } prefix && path.StartsWith(prefix, StringComparison.Ordinal) && FailPath is { } failure) {
            return new HttpResponseMessage(failure) { Content = new StringContent("{}") };
        }
        lock (_gate) {
            return Route(request.Method.Method, path, request.RequestUri.Query, body);
        }
    }

    private HttpResponseMessage Route(string method, string path, string query, string? body) {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (method, segments) {
            case ("GET", ["api", "Agent", "me"]):
                return AgentMeStatus is { } status ? new HttpResponseMessage(status) : Json(new JsonObject { ["id"] = ServiceAgentId, ["name"] = "Workflow" });
            case ("GET", ["api", "Tickets"]): {
                var rows = Tickets.Values.Select(t => (JsonNode)t.DeepClone());
                return Json(new JsonObject { ["tickets"] = new JsonArray([.. rows]) });
            }
            case ("GET", ["api", "Tickets", var id]):
                return Tickets.TryGetValue(int.Parse(id, CultureInfo.InvariantCulture), out var ticket)
                    ? Json(ticket.DeepClone())
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            case ("POST", ["api", "Tickets"]): {
                var update = JsonNode.Parse(body!)!.AsArray()[0]!.AsObject();
                var target = Tickets[update["id"]!.GetValue<int>()];
                foreach (var (key, value) in update) {
                    target[key] = value?.DeepClone();
                }
                return Json(target.DeepClone());
            }
            case ("GET", ["api", "Actions"]): {
                var ticketId = int.Parse(Query(query, "ticket_id"), CultureInfo.InvariantCulture);
                var rows = Actions.Where(a => a["ticket_id"]!.GetValue<int>() == ticketId).Reverse().Select(a => (JsonNode)a.DeepClone());
                return Json(new JsonObject { ["actions"] = new JsonArray([.. rows]) });
            }
            case ("POST", ["api", "Actions"]): {
                var posted = JsonNode.Parse(body!)!.AsArray()[0]!.AsObject();
                var action = posted.DeepClone().AsObject();
                action["id"] = ++_nextAction;
                action["who_agentid"] = ServiceAgentId;
                Actions.Add(action);
                if (posted["new_status"] is { } newStatus && Tickets.TryGetValue(posted["ticket_id"]!.GetValue<int>(), out var t)) {
                    t["status_id"] = newStatus.GetValue<int>();
                }
                return Json(new JsonArray(action.DeepClone()));
            }
            case ("GET", ["api", "Users", var id]):
                return Json(new JsonObject { ["id"] = int.Parse(id, CultureInfo.InvariantCulture), ["name"] = "Pat Example", ["password"] = "hunter2" });
            case ("GET", ["api", "Client", var id]):
                return Json(new JsonObject { ["id"] = int.Parse(id, CultureInfo.InvariantCulture), ["name"] = "Example Client", ["api_key"] = "client-key-123" });
            case ("GET", ["api", "Asset", var id]):
                return Json(new JsonObject { ["id"] = int.Parse(id, CultureInfo.InvariantCulture), ["inventory_number"] = "A-1" });
            case ("GET", ["api", "Category"]): {
                var list = int.Parse(Query(query, "type_id"), CultureInfo.InvariantCulture);
                var values = Categories.TryGetValue(list, out var found) ? found : [];
                return Json(new JsonArray([.. values.Select((v, i) => (JsonNode)new JsonObject { ["id"] = list * 100 + i, ["value"] = v, ["type_id"] = list })]));
            }
            case ("GET", ["api", "Team"]):
                return Json(new JsonArray([.. Teams.Select((t, i) => (JsonNode)new JsonObject { ["id"] = i + 1, ["name"] = t, ["inactive"] = false })]));
            case ("GET", ["api", "KBArticle"]): {
                var rows = KbArticles.Values.Select(a => (JsonNode)a.DeepClone());
                return Json(new JsonObject { ["articles"] = new JsonArray([.. rows]) });
            }
            case ("GET", ["api", "KBArticle", var id]):
                return KbArticles.TryGetValue(int.Parse(id, CultureInfo.InvariantCulture), out var article)
                    ? Json(article.DeepClone())
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            case ("GET", ["api", _]):
                return Json(new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "Value" }));
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        }
    }

    private static string Query(string query, string name) =>
        query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).First(p => p[0] == name)[1];

    private static HttpResponseMessage Json(JsonNode node) =>
        new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}

internal sealed class FakeModel : IWorkflowModelClient {
    private readonly ConcurrentQueue<Func<WorkflowModelRequest, CancellationToken, Task<WorkflowModelResponse>>> _script = new();

    public ConcurrentQueue<WorkflowModelRequest> Requests { get; } = new();

    public static WorkflowUsage Usage(long input = 1_000, long output = 200) => new(input, output, 0, 0);

    public FakeModel Then(WorkflowModelResponse response) {
        _script.Enqueue((_, _) => Task.FromResult(response));
        return this;
    }

    public FakeModel Then(Func<WorkflowModelRequest, CancellationToken, Task<WorkflowModelResponse>> respond) {
        _script.Enqueue(respond);
        return this;
    }

    public FakeModel Tool(string name, object input, WorkflowUsage? usage = null, string? id = null) =>
        Then(ToolUse([(name, input)], usage, id));

    public FakeModel Propose(object input) => Tool(WorkflowTools.Propose, input);

    public FakeModel EndTurn(WorkflowUsage? usage = null) => Then(new WorkflowModelResponse("end_turn", [], new object(), usage ?? Usage()));

    public static WorkflowModelResponse ToolUse(IEnumerable<(string Name, object Input)> calls, WorkflowUsage? usage = null, string? id = null) =>
        new("tool_use", [.. calls.Select((c, i) => new WorkflowToolCall(id ?? "toolu_" + i.ToString(CultureInfo.InvariantCulture), c.Name,
            JsonSerializer.SerializeToElement(c.Input)))], new object(), usage ?? Usage());

    public Task<WorkflowModelResponse> CreateAsync(WorkflowModelRequest request, CancellationToken cancellationToken) {
        Requests.Enqueue(request);
        return _script.TryDequeue(out var next)
            ? next(request, cancellationToken)
            : throw new InvalidOperationException("The fake model has no scripted response left.");
    }
}

internal sealed class WorkflowKit : IDisposable {
    internal static readonly HaloPsaConfig Config = new() { Url = "https://test.halopsa.com", ClientId = "user-oauth-client" };

    private readonly WorkflowTokenProvider _tokens;

    private WorkflowKit(WorkflowOptions options, ApiPolicyOptions policy, IWorkflowStore? store, ManualTimeProvider clock) {
        Options = options;
        Clock = clock;
        var http = new SingleHttpClientFactory(new HttpClient(Halo));
        _tokens = new WorkflowTokenProvider(Config, options, http, clock, Logs.CreateLogger<WorkflowTokenProvider>());
        Store = store ?? new MemoryWorkflowStore(clock);
        Inbox = new MemoryEventInbox(new EventInboxOptions(), clock);
        HaloClient = new WorkflowHalo(Config, options, _tokens, http, Logs, readCache: null);
        var workflowPolicy = new WorkflowPolicy(new ApiPolicy(policy), new ApiCatalogService());
        Agent = new WorkflowAgent(Model, HaloClient, options, Logs.CreateLogger<WorkflowAgent>());
        Proposer = new WorkflowProposer(Store, HaloClient, workflowPolicy, options, Metrics, clock, Logs.CreateLogger<WorkflowProposer>());
        Executor = new WorkflowExecutor(Store, HaloClient, workflowPolicy, options, Metrics, Logs.CreateLogger<WorkflowExecutor>());
        Approvals = new WorkflowApprovals(Store, HaloClient, Executor, options, Logs.CreateLogger<WorkflowApprovals>());
        Processor = new WorkflowEventProcessor(Inbox, Store, HaloClient, Agent, Proposer, Approvals, options, Metrics, clock,
            Logs.CreateLogger<WorkflowEventProcessor>());
        Worker = new WorkflowWorker(Inbox, Store, HaloClient, Processor, options, Metrics, clock, Logs.CreateLogger<WorkflowWorker>());
    }

    public FakeHalo Halo { get; } = new();
    public FakeModel Model { get; } = new();
    public RecordingLoggerFactory Logs { get; } = new();
    public WorkflowMetrics Metrics { get; } = new();
    public WorkflowOptions Options { get; }
    public ManualTimeProvider Clock { get; }
    public IWorkflowStore Store { get; }
    public MemoryEventInbox Inbox { get; }
    public WorkflowHalo HaloClient { get; }
    public WorkflowAgent Agent { get; }
    public WorkflowProposer Proposer { get; }
    public WorkflowExecutor Executor { get; }
    public WorkflowApprovals Approvals { get; }
    public WorkflowEventProcessor Processor { get; }
    public WorkflowWorker Worker { get; }
    public static string Tenant => HaloPsaReadCache.TenantKey(Config);

    public static WorkflowRule Rule(
        string name = "triage", int[]? events = null, WorkflowConditions? conditions = null, string[]? tools = null, int? maxTokens = null,
        int? timeoutSeconds = null) => new() {
        Name = name,
        Events = (events ?? [3]).ToHashSet(),
        Conditions = conditions ?? new WorkflowConditions(),
        Prompt = "Suggest a category, priority and team for new tickets.",
        AllowedTools = tools ?? [.. WorkflowTools.All.Select(t => t.Name).Where(n => !WorkflowTools.KbTools.Contains(n, StringComparer.Ordinal))],
        MaxTokens = maxTokens,
        TimeoutSeconds = timeoutSeconds
    };

    public static WorkflowOptions DefaultOptions(params WorkflowRule[] rules) => new() {
        Enabled = true,
        ApiKey = "test-key",
        ClientId = "workflow-client",
        ClientSecret = "workflow-secret",
        NoteOutcomeId = 7,
        Rules = rules.Length > 0 ? rules : [Rule()]
    };

    public static WorkflowKit Create(
        WorkflowOptions? options = null, ApiPolicyOptions? policy = null, IWorkflowStore? store = null, ManualTimeProvider? clock = null) =>
        new(options ?? DefaultOptions(), policy ?? new ApiPolicyOptions(), store, clock ?? new ManualTimeProvider());

    public async Task<EventEntry> EventAsync(int ticketId, int eventNumber = 3, int? agentId = null, string? deliveryId = null) {
        var name = CacheWebhookSetupEvents.Name(eventNumber);
        var delivery = new InboxDelivery("id:" + (deliveryId ?? Guid.NewGuid().ToString("N")), deliveryId, name, eventNumber, "ticket", ticketId, [],
            agentId, Clock.GetUtcNow());
        await Inbox.AppendAsync(Tenant, [delivery], CancellationToken.None);
        var page = await Inbox.ListAsync(Tenant, new EventQuery(null, null, new HashSet<EventStatus> { EventStatus.New, EventStatus.Claimed, EventStatus.Completed }, 500),
            CancellationToken.None);
        return page.Entries[^1];
    }

    public async Task<EventEntry> EntryAsync(string id) {
        var page = await Inbox.ListAsync(Tenant, new EventQuery(null, null, new HashSet<EventStatus> { EventStatus.New, EventStatus.Claimed, EventStatus.Completed }, 500),
            CancellationToken.None);
        return page.Entries.Single(e => e.Id == id);
    }

    public static object Proposal(object? changes = null, string? note = "Categorised as hardware.", string? reply = null) => new Dictionary<string, object?> {
        ["reasoning"] = "Printer problems are hardware issues.",
        ["changes"] = changes ?? new Dictionary<string, object> { ["category_1"] = "Hardware", ["priority_id"] = 3, ["team"] = "Hardware" },
        ["private_note"] = note,
        ["draft_reply"] = reply
    }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value);

    public async Task<WorkflowProposal> ProposeAsync(int ticketId, object? changes = null, string? reply = null) {
        Halo.AddTicket(ticketId);
        Model.Propose(Proposal(changes, reply: reply));
        var entry = await EventAsync(ticketId);
        var note = await Processor.ProcessAsync(entry, CancellationToken.None);
        var all = await Store.ListAsync(Tenant, new ProposalQuery(ticketId, null, 10), CancellationToken.None);
        return all.Count == 1 ? all[0] : throw new InvalidOperationException("no proposal: " + note);
    }

    public void Dispose() => _tokens.Dispose();
}

internal static class CacheWebhookSetupEvents {
    internal static string Name(int number) =>
        HaloPsaMcp.Modules.HaloPsa.Services.CacheWebhookSetup.Events.First(e => e.Number == number).Name;
}
