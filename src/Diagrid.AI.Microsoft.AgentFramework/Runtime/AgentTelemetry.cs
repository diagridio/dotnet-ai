// Copyright (c) 2026-present Diagrid Inc
// 
// Licensed under the Business Source License 1.1 (BSL 1.1).
// You may not use this file except in compliance with the License.
// 
// The full license terms, including the Additional Use Grant,
// are available in the LICENSE.md file at the root of this repository.
//
// Change Date: March 1, 2030
// On the Change Date, this software will be available under
// the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Diagrid.AI.Microsoft.AgentFramework.Hosting;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Diagrid.AI.Microsoft.AgentFramework.Runtime;

/// <summary>
/// Emits the <c>invoke_agent</c> and <c>execute_tool</c> spans the workflow path would otherwise lose.
/// Microsoft Agent Framework creates them inside <c>OpenTelemetryAgent</c> and
/// <c>FunctionInvokingChatClient</c>, neither of which runs here, so their names, tags and
/// <see cref="ActivitySource"/> are reproduced. Nothing is recorded unless the application listens to
/// that source.
/// </summary>
internal static class AgentTelemetry
{
    internal const string DefaultSourceName = "Experimental.Microsoft.Agents.AI";

    private const string CaptureContentVariable = "OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT";

    private static readonly ConcurrentDictionary<string, ActivitySource> Sources = new(StringComparer.Ordinal);

    // invoke_agent spans still running in this process, by traceparent.
    private static readonly ConcurrentDictionary<string, Activity> LiveInvocations = new(StringComparer.Ordinal);

    private static readonly AsyncLocal<bool> InsideInvocation = new();

    /// <summary>
    /// The source name an <see cref="OpenTelemetryAgent"/> was configured with.
    /// </summary>
    internal static string GetSourceName(OpenTelemetryAgent agent) => SourceNameField(agent);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sourceName")]
    private static extern ref string SourceNameField(OpenTelemetryAgent agent);

    /// <summary>
    /// Whether an <see cref="OpenTelemetryAgent"/> instruments its inner agent's chat client.
    /// </summary>
    internal static bool AutoWiresChatClient(OpenTelemetryAgent agent) => AutoWireField(agent);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_autoWireChatClient")]
    private static extern ref bool AutoWireField(OpenTelemetryAgent agent);

    /// <summary>
    /// Returns the registered agent, or <c>null</c>. It is only created here when the run would create it
    /// anyway: creating a second agent of the same name would replace the chat client and tools registered
    /// under that name. Telemetry must not fail a run, and a caller does not have to host the agent it
    /// invokes.
    /// </summary>
    internal static AIAgent? TryGetAgent(
        AgentRegistry registry,
        string agentName,
        string? chatClientKey,
        IServiceProvider serviceProvider)
    {
        try
        {
            if (registry.TryGetCreated(agentName, chatClientKey) is { } created)
            {
                return created;
            }

            return serviceProvider.GetService<ChatClientRegistry>()?.Contains(agentName) is true
                ? null
                : registry.Get(agentName, chatClientKey, serviceProvider);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Marks the current async flow as running within an agent invocation until disposed.
    /// </summary>
    internal static Restore EnterInvocation()
    {
        var previous = InsideInvocation.Value;
        InsideInvocation.Value = true;
        return new Restore(() => InsideInvocation.Value = previous);
    }

    /// <summary>
    /// Makes the live <c>invoke_agent</c> span identified by <paramref name="traceParent"/> current
    /// until disposed, provided the chat client is instrumented and that span is in this process.
    /// </summary>
    internal static Restore UseInvocationAsCurrent(IChatClient chatClient, string? traceParent)
    {
        if (traceParent is null ||
            chatClient.GetService<OpenTelemetryChatClient>() is null ||
            !LiveInvocations.TryGetValue(traceParent, out var invocation) ||
            invocation.IsStopped)
        {
            return default;
        }

        var previous = Activity.Current;
        Activity.Current = invocation;
        return new Restore(() => Activity.Current = previous);
    }

    /// <summary>
    /// Starts the <c>invoke_agent</c> span for one run.
    /// </summary>
    internal static InvocationSpan StartInvokeAgent(
        AIAgent? agent,
        string agentName,
        string? conversationId,
        string? message)
    {
        var instrumentation = agent?.GetService<OpenTelemetryAgent>();
        var source = GetSource(instrumentation is null ? DefaultSourceName : GetSourceName(instrumentation));

        // Set at creation so samplers can see them.
        var tags = new ActivityTagsCollection
        {
            { "gen_ai.operation.name", "invoke_agent" },
            { "gen_ai.agent.name", agentName }
        };
        AddIfPresent(tags, "gen_ai.agent.id", agent?.Id);
        AddIfPresent(tags, "gen_ai.agent.description", agent?.Description);
        AddIfPresent(tags, "gen_ai.provider.name", agent?.GetService<AIAgentMetadata>()?.ProviderName);
        AddIfPresent(tags, "gen_ai.request.model", agent?.GetService<ChatClientMetadata>()?.DefaultModelId);
        AddIfPresent(tags, "gen_ai.conversation.id", conversationId);
        if (!InsideInvocation.Value)
        {
            tags.Add("gen_ai.agent.invocation.root", true);
        }

        var name = agent is null ? $"invoke_agent {agentName}" : $"invoke_agent {agentName}({agent.Id})";
        var activity = source.StartActivity(name, ActivityKind.Internal, default(ActivityContext), tags);
        if (activity is null)
        {
            return default;
        }

        var sensitive = instrumentation?.EnableSensitiveData ?? CaptureContentByDefault();
        if (sensitive && message is not null)
        {
            activity.SetTag("gen_ai.input.messages", SerializeMessage("user", message, finishReason: null));
        }

        if (activity.IdFormat == ActivityIdFormat.W3C && activity.Id is { } traceParent)
        {
            LiveInvocations[traceParent] = activity;
        }

        return new InvocationSpan(activity, sensitive);
    }

    /// <summary>
    /// Starts the <c>execute_tool</c> span for one tool call, parented to the run's
    /// <c>invoke_agent</c> span when there is one.
    /// </summary>
    internal static ToolSpan StartExecuteTool(
        AIAgent? agent,
        AIFunction function,
        ExecuteToolInput input)
    {
        var instrumentation = agent?.GetService<OpenTelemetryAgent>();
        // From the agent itself: ChatClientRegistry is keyed by name only, so it may hold the client of a
        // same-named agent registered under another key.
        var chatTelemetry = agent?.GetService<IChatClient>()?.GetService<OpenTelemetryChatClient>();
        // The same source as invoke_agent, so collecting it captures both.
        var source = GetSource(instrumentation is null ? DefaultSourceName : GetSourceName(instrumentation));

        ActivityContext parent = default;
        if (input.TraceParent is not null)
        {
            ActivityContext.TryParse(input.TraceParent, input.TraceState, out parent);
        }

        var tags = new ActivityTagsCollection
        {
            { "gen_ai.operation.name", "execute_tool" },
            { "gen_ai.tool.type", "function" },
            { "gen_ai.tool.call.id", input.CallId },
            { "gen_ai.tool.name", function.Name }
        };
        AddIfPresent(tags, "gen_ai.tool.description", function.Description);

        var previous = Activity.Current;
        var activity = source.StartActivity($"execute_tool {function.Name}", ActivityKind.Internal, parent, tags);
        if (activity is null)
        {
            return default;
        }

        // An explicit parent context cuts the in-process chain that baggage is inherited through.
        if (previous is not null)
        {
            foreach (var (key, value) in previous.Baggage.Reverse())
            {
                activity.SetBaggage(key, value);
            }
        }

        var sensitive = instrumentation?.EnableSensitiveData
                        ?? chatTelemetry?.EnableSensitiveData
                        ?? CaptureContentByDefault();
        if (sensitive)
        {
            activity.SetTag("gen_ai.tool.call.arguments", input.ArgumentsJson);
        }

        return new ToolSpan(activity, previous, sensitive);
    }

    private static ActivitySource GetSource(string name) =>
        Sources.GetOrAdd(name, static n => new ActivitySource(n));

    private static bool CaptureContentByDefault() =>
        string.Equals(Environment.GetEnvironmentVariable(CaptureContentVariable), "true", StringComparison.OrdinalIgnoreCase);

    private static void AddIfPresent(ActivityTagsCollection tags, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            tags.Add(key, value);
        }
    }

    private static void RecordError(Activity activity, Exception exception)
    {
        activity.SetTag("error.type", exception.GetType().FullName);
        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
    }

    // The message shape of the GenAI conventions. Written by hand to stay trim and AOT safe.
    private static string SerializeMessage(string role, string content, string? finishReason)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("role", role);
            writer.WriteStartArray("parts");
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("content", content);
            writer.WriteEndObject();
            writer.WriteEndArray();
            if (finishReason is not null)
            {
                writer.WriteString("finish_reason", finishReason);
            }

            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Undoes an ambient change on dispose.
    /// </summary>
    internal readonly struct Restore(Action? restore) : IDisposable
    {
        public void Dispose() => restore?.Invoke();
    }

    /// <summary>
    /// A running <c>invoke_agent</c> span. The default value records nothing.
    /// </summary>
    internal readonly struct InvocationSpan(Activity? activity, bool sensitive) : IDisposable
    {
        public string? TraceParent => activity?.IdFormat == ActivityIdFormat.W3C ? activity.Id : null;

        public string? TraceState => activity?.TraceStateString;

        public void SetResponse(AgentResponse response, string? modelId)
        {
            if (activity is null)
            {
                return;
            }

            if (response.ResponseId is { } responseId)
            {
                activity.SetTag("gen_ai.response.id", responseId);
            }

            if (modelId is not null)
            {
                activity.SetTag("gen_ai.response.model", modelId);
            }

            if (response.FinishReason is { } reason)
            {
                activity.SetTag("gen_ai.response.finish_reasons", new[] { reason.Value });
            }

            if (response.Usage?.InputTokenCount is { } inputTokens)
            {
                activity.SetTag("gen_ai.usage.input_tokens", (int)inputTokens);
            }

            if (response.Usage?.OutputTokenCount is { } outputTokens)
            {
                activity.SetTag("gen_ai.usage.output_tokens", (int)outputTokens);
            }

            if (sensitive)
            {
                activity.SetTag(
                    "gen_ai.output.messages",
                    SerializeMessage("assistant", response.Text, response.FinishReason?.Value));
            }
        }

        public void SetError(Exception exception)
        {
            if (activity is not null)
            {
                RecordError(activity, exception);
            }
        }

        public void Dispose()
        {
            if (activity is null)
            {
                return;
            }

            if (activity.Id is { } id)
            {
                LiveInvocations.TryRemove(id, out _);
            }

            activity.Dispose();
        }
    }

    /// <summary>
    /// A running <c>execute_tool</c> span. The default value records nothing.
    /// </summary>
    internal readonly struct ToolSpan(Activity? activity, Activity? previous, bool sensitive) : IDisposable
    {
        public void SetResult(string resultJson)
        {
            if (sensitive)
            {
                activity?.SetTag("gen_ai.tool.call.result", resultJson);
            }
        }

        public void SetError(Exception exception)
        {
            if (activity is not null)
            {
                RecordError(activity, exception);
            }
        }

        public void Dispose()
        {
            if (activity is null)
            {
                return;
            }

            activity.Dispose();
            Activity.Current = previous;
        }
    }
}
