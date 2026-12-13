using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HaloPsaMcp.Modules.Workflow;

/// <summary>
/// Chat Completions client for OpenAI, Azure OpenAI / Microsoft Foundry, GitHub Models,
/// Gemini's OpenAI-compatible endpoint, and self-hosted gateways (Ollama, LiteLLM, vLLM).
/// </summary>
internal sealed class OpenAiWorkflowModelClient(
    IHttpClientFactory httpFactory, WorkflowOptions options, TimeProvider clock) : IWorkflowModelClient {
    internal const string HttpClientName = "workflow-openai";
    private const int MaxRetries = 2;

    public async Task<WorkflowModelResponse> CreateAsync(WorkflowModelRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        var endpoint = ResolveEndpoint(options.Provider, options.BaseUrl, options.ApiVersion, request.Model);
        var payload = BuildRequestBody(request).ToJsonString();
        var client = httpFactory.CreateClient(HttpClientName);

        for (var attempt = 0; ; attempt++) {
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            ApplyAuth(message);

            using var response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) {
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return ParseResponse(json);
            }

            if (attempt < MaxRetries && IsTransient(response.StatusCode)) {
                var delay = RetryDelay(response, attempt);
                await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            throw new WorkflowModelException(
                $"Workflow model request failed ({((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}).");
        }
    }

    internal static Uri ResolveEndpoint(string provider, string? baseUrl, string? apiVersion, string model) {
        var root = (baseUrl ?? WorkflowOptions.DefaultBaseUrlFor(provider)
            ?? throw new InvalidOperationException($"{WorkflowOptions.BaseUrlEnv} is required for provider '{provider}'")).TrimEnd('/');

        if (root.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) {
            return provider == WorkflowOptions.AzureOpenAiProvider && !string.IsNullOrWhiteSpace(apiVersion)
                && !root.Contains('?', StringComparison.Ordinal)
                ? new Uri($"{root}?api-version={Uri.EscapeDataString(apiVersion)}")
                : new Uri(root);
        }

        if (provider == WorkflowOptions.AzureOpenAiProvider) {
            if (!string.IsNullOrWhiteSpace(apiVersion)) {
                var path = root.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase)
                    ? $"{root}/chat/completions"
                    : $"{root}/openai/deployments/{Uri.EscapeDataString(model)}/chat/completions";
                return new Uri($"{path}?api-version={Uri.EscapeDataString(apiVersion)}");
            }
            var v1Path = root.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase)
                || root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? $"{root}/chat/completions"
                : $"{root}/openai/v1/chat/completions";
            return new Uri(v1Path);
        }

        return new Uri($"{root}/chat/completions");
    }

    internal static JsonObject BuildRequestBody(WorkflowModelRequest request) {
        var messages = new JsonArray {
            new JsonObject { ["role"] = "system", ["content"] = request.System }
        };
        foreach (var message in request.Messages) {
            AppendMessage(messages, message);
        }

        var body = new JsonObject {
            ["model"] = request.Model,
            ["max_completion_tokens"] = request.MaxTokens,
            ["messages"] = messages
        };
        if (ToReasoningEffort(request.Effort) is { } effort) {
            body["reasoning_effort"] = effort;
        }
        if (request.Tools.Count > 0) {
            body["tools"] = new JsonArray([.. request.Tools.Select(ToTool)]);
        }
        return body;
    }

    internal static WorkflowModelResponse ParseResponse(string json) {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) {
            throw new WorkflowModelException("Workflow model response had no choices.");
        }

        var choice = choices[0];
        var finishReason = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? fr.GetString()
            : null;
        if (!choice.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) {
            throw new WorkflowModelException("Workflow model response had no message.");
        }

        var hasRefusal = msg.TryGetProperty("refusal", out var refusal)
            && refusal.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(refusal.GetString());

        var calls = new List<WorkflowToolCall>();
        if (msg.TryGetProperty("tool_calls", out var rawCalls) && rawCalls.ValueKind == JsonValueKind.Array) {
            foreach (var item in rawCalls.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object) {
                    continue;
                }
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                if (!item.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object) {
                    continue;
                }
                var name = fn.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() ?? "" : "";
                var rawArgs = fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String
                    ? argsEl.GetString()
                    : null;
                calls.Add(new WorkflowToolCall(id, name, ParseArguments(rawArgs)));
            }
        }

        var stopReason = finishReason switch {
            _ when hasRefusal || string.Equals(finishReason, "content_filter", StringComparison.Ordinal) => "refusal",
            "length" => "max_tokens",
            _ when calls.Count > 0 => "tool_use",
            _ => "end_turn"
        };

        var assistantMessage = CopyAssistantMessage(msg);
        var usage = ParseUsage(root);
        return new WorkflowModelResponse(stopReason, calls, assistantMessage, usage);
    }

    private void ApplyAuth(HttpRequestMessage request) {
        if (options.Provider == WorkflowOptions.AzureOpenAiProvider) {
            request.Headers.TryAddWithoutValidation("api-key", options.ApiKey);
        } else {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    private static void AppendMessage(JsonArray target, WorkflowMessage message) {
        switch (message) {
            case WorkflowUserText text:
                target.Add(new JsonObject { ["role"] = "user", ["content"] = text.Text });
                break;
            case WorkflowAssistantTurn { Content: JsonNode node }:
                target.Add(node.DeepClone());
                break;
            case WorkflowToolResults results:
                foreach (var result in results.Results) {
                    target.Add(new JsonObject {
                        ["role"] = "tool",
                        ["tool_call_id"] = result.ToolUseId,
                        ["content"] = result.IsError ? "Error: " + result.Content : result.Content
                    });
                }
                break;
            default:
                throw new ArgumentException("unsupported workflow message", nameof(message));
        }
    }

    private static JsonObject ToTool(WorkflowToolSpec tool) => new() {
        ["type"] = "function",
        ["function"] = new JsonObject {
            ["name"] = tool.Name,
            ["description"] = tool.Description,
            ["parameters"] = new JsonObject {
                ["type"] = "object",
                ["properties"] = tool.Properties(),
                ["required"] = new JsonArray([.. tool.RequiredFields.Select(r => (JsonNode)r)]),
                ["additionalProperties"] = false
            }
        }
    };

    private static string? ToReasoningEffort(string effort) => effort switch {
        WorkflowOptions.NoEffort => null,
        "low" => "low",
        "medium" => "medium",
        "high" or "xhigh" or "max" => "high",
        _ => null
    };

    private static JsonElement ParseArguments(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
        try {
            using var parsed = JsonDocument.Parse(raw);
            return parsed.RootElement.Clone();
        } catch (JsonException) {
            using var invalid = JsonDocument.Parse("null");
            return invalid.RootElement.Clone();
        }
    }

    private static JsonObject CopyAssistantMessage(JsonElement msg) {
        var copy = new JsonObject { ["role"] = "assistant" };
        if (msg.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null) {
            copy["content"] = JsonNode.Parse(content.GetRawText());
        } else {
            copy["content"] = null;
        }
        if (msg.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array) {
            copy["tool_calls"] = JsonNode.Parse(toolCalls.GetRawText());
        }
        return copy;
    }

    private static WorkflowUsage ParseUsage(JsonElement root) {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) {
            return new WorkflowUsage(0, 0, 0, 0);
        }
        var prompt = Long(usage, "prompt_tokens");
        var completion = Long(usage, "completion_tokens");
        var cached = usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? Math.Min(Long(details, "cached_tokens"), prompt)
            : 0;
        return new WorkflowUsage(prompt - cached, completion, cached, 0);
    }

    private static long Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n > 0 ? n : 0;

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private TimeSpan RetryDelay(HttpResponseMessage response, int attempt) {
        if (response.Headers.RetryAfter is { Delta: { } delta } && delta > TimeSpan.Zero) {
            return delta <= TimeSpan.FromSeconds(5) ? delta : TimeSpan.FromSeconds(5);
        }
        if (response.Headers.RetryAfter is { Date: { } date }) {
            var wait = date - clock.GetUtcNow();
            if (wait > TimeSpan.Zero) {
                return wait <= TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(5);
            }
        }
        return TimeSpan.FromMilliseconds(500 * (attempt + 1));
    }
}
