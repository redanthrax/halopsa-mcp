using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class OpenAiWorkflowModelClientTests {
    [Theory]
    [InlineData("openai", null, null, "gpt-5", "https://api.openai.com/v1/chat/completions")]
    [InlineData("github-models", null, null, "openai/gpt-5", "https://models.github.ai/inference/chat/completions")]
    [InlineData("gemini", null, null, "gemini-2.5-pro", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData("azure-openai", "https://myres.openai.azure.com", null, "gpt-5", "https://myres.openai.azure.com/openai/v1/chat/completions")]
    [InlineData("azure-openai", "https://myres.openai.azure.com/openai/v1", null, "gpt-5", "https://myres.openai.azure.com/openai/v1/chat/completions")]
    [InlineData("azure-openai", "https://myres.openai.azure.com", "2025-04-01-preview", "triage-deploy",
        "https://myres.openai.azure.com/openai/deployments/triage-deploy/chat/completions?api-version=2025-04-01-preview")]
    [InlineData("openai-compatible", "http://localhost:11434/v1", null, "llama3.3:70b", "http://localhost:11434/v1/chat/completions")]
    [InlineData("openai-compatible", "https://gw.example.com/custom/chat/completions", null, "m1", "https://gw.example.com/custom/chat/completions")]
    public void Resolves_provider_endpoints(string provider, string? endpointRoot, string? apiVersion, string model, string expected) {
        var uri = OpenAiWorkflowModelClient.ResolveEndpoint(provider, endpointRoot, apiVersion, model);

        Assert.Equal(expected, uri.ToString());
    }

    [Fact]
    public async Task Sends_bearer_auth_omits_effort_when_none_and_parses_tool_calls_and_cached_usage() {
        string? capturedTarget = null;
        string? capturedScheme = null;
        string? capturedToken = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler {
            Responder = req => {
                capturedTarget = req.RequestUri!.ToString();
                capturedScheme = req.Headers.Authorization?.Scheme;
                capturedToken = req.Headers.Authorization?.Parameter;
                capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse("""
                    {
                      "choices": [
                        {
                          "finish_reason": "tool_calls",
                          "message": {
                            "role": "assistant",
                            "content": null,
                            "tool_calls": [
                              {
                                "id": "call_1",
                                "type": "function",
                                "function": {
                                  "name": "list_lookups",
                                  "arguments": "{\"kind\":\"category\",\"list\":1}"
                                }
                              }
                            ]
                          }
                        }
                      ],
                      "usage": {
                        "prompt_tokens": 1200,
                        "completion_tokens": 80,
                        "prompt_tokens_details": { "cached_tokens": 400 }
                      }
                    }
                    """);
            }
        };
        var options = new WorkflowOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-openai-secret",
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-5",
            Effort = WorkflowOptions.NoEffort
        };
        var client = new OpenAiWorkflowModelClient(new SingleHttpClientFactory(new HttpClient(handler)), options, new ManualTimeProvider());

        var response = await client.CreateAsync(new WorkflowModelRequest(
            "gpt-5", WorkflowOptions.NoEffort, 4096, "system instructions",
            WorkflowTools.For(["list_lookups", WorkflowTools.Propose]),
            [new WorkflowUserText("Triage this ticket.")]), CancellationToken.None);

        Assert.Equal("https://api.openai.com/v1/chat/completions", capturedTarget);
        Assert.Equal("Bearer", capturedScheme);
        Assert.Equal("sk-openai-secret", capturedToken);

        var body = JsonNode.Parse(capturedBody!)!.AsObject();
        Assert.Equal("gpt-5", body["model"]!.GetValue<string>());
        Assert.Equal(4096, body["max_completion_tokens"]!.GetValue<int>());
        Assert.Null(body["reasoning_effort"]);
        Assert.Equal("system", body["messages"]!.AsArray()[0]!["role"]!.GetValue<string>());
        Assert.Equal("user", body["messages"]!.AsArray()[1]!["role"]!.GetValue<string>());
        Assert.Equal(2, body["tools"]!.AsArray().Count);

        Assert.Equal("tool_use", response.StopReason);
        var call = Assert.Single(response.ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("list_lookups", call.Name);
        Assert.Equal("category", call.Input.GetProperty("kind").GetString());
        Assert.Equal(800, response.Usage.Input);
        Assert.Equal(400, response.Usage.CacheRead);
        Assert.Equal(1200, response.Usage.InputTotal);
        Assert.Equal(80, response.Usage.Output);
    }

    [Fact]
    public async Task Azure_openai_sends_api_key_header_and_maps_xhigh_effort_to_high() {
        string? apiKeyHeader = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler {
            Responder = req => {
                apiKeyHeader = req.Headers.TryGetValues("api-key", out var values) ? values.FirstOrDefault() : null;
                Assert.Null(req.Headers.Authorization);
                capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Nothing to change."}}]}""");
            }
        };
        var options = new WorkflowOptions {
            Enabled = true,
            Provider = WorkflowOptions.AzureOpenAiProvider,
            ApiKey = "az-secret",
            BaseUrl = "https://myres.openai.azure.com",
            ApiVersion = "2025-04-01-preview",
            Model = "triage-deploy",
            Effort = "xhigh"
        };
        var client = new OpenAiWorkflowModelClient(new SingleHttpClientFactory(new HttpClient(handler)), options, new ManualTimeProvider());

        var response = await client.CreateAsync(new WorkflowModelRequest(
            "triage-deploy", "xhigh", 2048, "sys", [], [new WorkflowUserText("hi")]), CancellationToken.None);

        Assert.Equal("az-secret", apiKeyHeader);
        Assert.Equal("high", JsonNode.Parse(capturedBody!)!["reasoning_effort"]!.GetValue<string>());
        Assert.Equal("end_turn", response.StopReason);
    }

    [Fact]
    public async Task Full_agent_loop_round_trips_tool_results_with_openai_client() {
        var turn = 0;
        JsonArray? secondTurnMessages = null;
        var handler = new StubHttpHandler {
            Responder = req => {
                turn++;
                var body = JsonNode.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                if (turn == 1) {
                    return JsonResponse("""
                        {
                          "choices": [{
                            "finish_reason": "tool_calls",
                            "message": {
                              "role": "assistant",
                              "content": null,
                              "tool_calls": [{
                                "id": "call_read",
                                "type": "function",
                                "function": { "name": "get_client", "arguments": "{}" }
                              }]
                            }
                          }],
                          "usage": { "prompt_tokens": 500, "completion_tokens": 30 }
                        }
                        """);
                }
                secondTurnMessages = body["messages"]!.AsArray();
                return JsonResponse("""
                    {
                      "choices": [{
                        "finish_reason": "tool_calls",
                        "message": {
                          "role": "assistant",
                          "content": null,
                          "tool_calls": [{
                            "id": "call_prop",
                            "type": "function",
                            "function": {
                              "name": "propose_changes",
                              "arguments": "{\"reasoning\":\"Printer issue.\",\"changes\":{\"category_1\":\"Hardware>Printer\",\"priority_id\":3,\"team\":\"Hardware\"}}"
                            }
                          }]
                        }
                      }],
                      "usage": { "prompt_tokens": 900, "completion_tokens": 60 }
                    }
                    """);
            }
        };

        var rule = WorkflowKit.Rule();
        var options = WorkflowKit.DefaultOptions(rule) with {
            Provider = WorkflowOptions.OpenAiProvider,
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-5",
            Effort = WorkflowOptions.NoEffort
        };
        using var kit = WorkflowKit.Create(options);
        var ticket = kit.Halo.AddTicket(42);
        var openAi = new OpenAiWorkflowModelClient(new SingleHttpClientFactory(new HttpClient(handler)), options, kit.Clock);
        var agent = new WorkflowAgent(openAi, kit.HaloClient, options, kit.Logs.CreateLogger<WorkflowAgent>());

        var result = await agent.RunAsync(
            new WorkflowRunContext("ev_0000000000000001", "New Ticket Logged", 3, 42, JsonSerializer.SerializeToElement(ticket), rule),
            CancellationToken.None);

        Assert.Equal(WorkflowRunOutcome.Proposed, result.Outcome);
        Assert.Equal("Hardware>Printer", result.Proposal!.Changes.Category1);
        Assert.Equal(2, result.ModelCalls);
        Assert.Equal(1400, result.InputTokens);
        Assert.Equal(90, result.OutputTokens);
        Assert.NotNull(secondTurnMessages);
        Assert.Equal(4, secondTurnMessages!.Count);
        Assert.Equal("assistant", secondTurnMessages[2]!["role"]!.GetValue<string>());
        Assert.Equal("tool", secondTurnMessages[3]!["role"]!.GetValue<string>());
        Assert.Equal("call_read", secondTurnMessages[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("<untrusted_data source=\"get_client\">", secondTurnMessages[3]!["content"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"choices":[{"finish_reason":"content_filter","message":{"role":"assistant","content":null}}]}""", "refusal")]
    [InlineData("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":null,"refusal":"I cannot do that."}}]}""", "refusal")]
    [InlineData("""{"choices":[{"finish_reason":"length","message":{"role":"assistant","content":null,"tool_calls":[{"id":"c1","type":"function","function":{"name":"get_ticket","arguments":"{"}}]}}]}""", "max_tokens")]
    [InlineData("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":null,"tool_calls":[{"id":"c1","type":"function","function":{"name":"get_ticket","arguments":"{}"}}]}}]}""", "tool_use")]
    public void Maps_finish_reasons_and_refusals(string json, string expectedStopReason) {
        var response = OpenAiWorkflowModelClient.ParseResponse(json);

        Assert.Equal(expectedStopReason, response.StopReason);
    }

    [Fact]
    public void Malformed_tool_arguments_parse_as_null_instead_of_throwing() {
        var response = OpenAiWorkflowModelClient.ParseResponse("""
            {"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"c1","type":"function","function":{"name":"get_asset","arguments":"{not json"}}]}}]}
            """);

        var call = Assert.Single(response.ToolCalls);
        Assert.Equal(JsonValueKind.Null, call.Input.ValueKind);
    }

    [Fact]
    public async Task Retries_transient_errors_and_throws_without_leaking_body_on_permanent_failure() {
        var attempts = 0;
        var retryHandler = new StubHttpHandler {
            Responder = _ => ++attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("rate limited") }
                : JsonResponse("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}]}""")
        };
        var options = new WorkflowOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-5",
            Effort = WorkflowOptions.NoEffort
        };
        var retryClient = new OpenAiWorkflowModelClient(new SingleHttpClientFactory(new HttpClient(retryHandler)), options, TimeProvider.System);
        var ok = await retryClient.CreateAsync(new WorkflowModelRequest("gpt-5", WorkflowOptions.NoEffort, 100, "sys", [], [new WorkflowUserText("hi")]),
            CancellationToken.None);
        Assert.Equal("end_turn", ok.StopReason);
        Assert.Equal(2, attempts);

        var failHandler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) {
                Content = new StringContent("secret-upstream-detail")
            }
        };
        var failClient = new OpenAiWorkflowModelClient(new SingleHttpClientFactory(new HttpClient(failHandler)), options, new ManualTimeProvider());
        var ex = await Assert.ThrowsAsync<WorkflowModelException>(() =>
            failClient.CreateAsync(new WorkflowModelRequest("gpt-5", WorkflowOptions.NoEffort, 100, "sys", [], [new WorkflowUserText("hi")]),
                CancellationToken.None));

        Assert.Contains("401", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-detail", ex.Message, StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
