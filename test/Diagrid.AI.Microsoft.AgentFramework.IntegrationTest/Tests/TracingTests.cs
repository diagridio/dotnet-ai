// Copyright (c) 2026-present Diagrid Inc
//
// Licensed under the Business Source License 1.1 (BSL 1.1).

using System.Collections.Concurrent;
using System.Diagnostics;
using Diagrid.AI.Microsoft.AgentFramework.Hosting;

namespace Diagrid.AI.Microsoft.AgentFramework.IntegrationTest.Tests;

/// <summary>
/// Validates the span tree of a durable run against a real sidecar. Only the Agent Framework source is
/// listened to, so nothing relies on the application also collecting the workflow or sidecar spans.
/// </summary>
[Collection(DaprFixture.Collection)]
public sealed class TracingTests(DaprFixture fixture)
{
    private const string SourceName = "Experimental.Microsoft.Agents.AI";

    [Fact]
    public async Task RunAgentAsync_NestsChatAndToolSpansUnderInvokeAgent()
    {
        using var capture = new SpanCapture();
        using var request = new Activity("request").Start();

        await fixture.Invoker.RunAgentAsync(
            fixture.Invoker.GetAgent(UsageMockChatClient.AgentName), "go",
            cancellationToken: TestContext.Current.CancellationToken);

        var invocation = AssertInvocationTree(capture, request.TraceId);
        Assert.Null(invocation.GetTagItem("gen_ai.conversation.id"));
    }

    [Fact]
    public async Task RunAgentAsync_InSession_KeepsEachTurnInItsOwnTrace()
    {
        using var capture = new SpanCapture();
        var session = await fixture.Invoker.CreateSessionAsync(
            fixture.WorkflowClient, cancellationToken: TestContext.Current.CancellationToken);

        using var request = new Activity("turn").Start();
        await fixture.Invoker.RunAgentAsync(
            fixture.Invoker.GetAgent(UsageMockChatClient.AgentName), "go", session,
            cancellationToken: TestContext.Current.CancellationToken);

        var invocation = AssertInvocationTree(capture, request.TraceId);
        Assert.Equal(session.GetSessionInstanceId(), invocation.GetTagItem("gen_ai.conversation.id"));
    }

    private static Activity AssertInvocationTree(SpanCapture capture, ActivityTraceId traceId)
    {
        var spans = capture.Spans.Where(a => a.TraceId == traceId).ToList();
        var invocation = Assert.Single(spans, a => a.DisplayName.StartsWith("invoke_agent ", StringComparison.Ordinal));
        var tool = Assert.Single(spans, a => a.DisplayName.StartsWith("execute_tool ", StringComparison.Ordinal));
        var chats = spans.Where(a => a.GetTagItem("gen_ai.operation.name") as string == "chat").ToList();

        Assert.Equal(2, chats.Count);
        Assert.All(chats.Append(tool), a => Assert.Equal(invocation.SpanId, a.ParentSpanId));
        Assert.Equal(ActivityKind.Internal, invocation.Kind);
        Assert.Equal(UsageMockChatClient.AgentName, invocation.GetTagItem("gen_ai.agent.name"));
        Assert.Equal("Traced agent", invocation.GetTagItem("gen_ai.agent.description"));
        Assert.Equal(true, invocation.GetTagItem("gen_ai.agent.invocation.root"));
        Assert.Equal(20, invocation.GetTagItem("gen_ai.usage.input_tokens"));
        Assert.Equal(4, invocation.GetTagItem("gen_ai.usage.output_tokens"));
        Assert.Equal(ToolCallMockChatClient.ToolCallId, tool.GetTagItem("gen_ai.tool.call.id"));
        return invocation;
    }

    private sealed class SpanCapture : IDisposable
    {
        private readonly ActivityListener _listener;

        public SpanCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Spans.Enqueue
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<Activity> Spans { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
