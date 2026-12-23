// Copyright (c) 2026-present Diagrid Inc
//
// Licensed under the Business Source License 1.1 (BSL 1.1).

using System.Diagnostics;
using Diagrid.AI.Microsoft.AgentFramework.Hosting;
using Diagrid.AI.Microsoft.AgentFramework.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Diagrid.AI.Microsoft.AgentFramework.Test.Runtime;

public sealed class AgentTelemetryTests
{
    [Fact]
    public void UnwrapOpenTelemetry_WrappedAgent_ReturnsInnerAgentAndTelemetry()
    {
        var inner = new ChatClientAgent(new Mock<IChatClient>().Object, name: "a");
        var wrapped = inner.AsBuilder().UseOpenTelemetry("custom").Build();

        var result = DaprAgentsBuilder.UnwrapOpenTelemetry(wrapped, out var telemetry);

        Assert.Same(inner, result);
        Assert.NotNull(telemetry);
        Assert.Equal("custom", AgentTelemetry.GetSourceName(telemetry));
    }

    [Fact]
    public void StartInvokeAgent_UsesWrapperSourceAndMarksOnlyTheOutermostRoot()
    {
        using var listener = Listen("invoke-source");
        var agent = new ChatClientAgent(new Mock<IChatClient>().Object, name: "a")
            .AsBuilder().UseOpenTelemetry("invoke-source").Build();

        using var outer = AgentTelemetry.StartInvokeAgent(agent, "a", conversationId: null, message: "hi");
        var outerActivity = Activity.Current!;
        using var scope = AgentTelemetry.EnterInvocation();
        using var nested = AgentTelemetry.StartInvokeAgent(agent, "a", conversationId: null, message: "hi");
        var nestedActivity = Activity.Current!;

        Assert.Equal($"invoke_agent a({agent.Id})", outerActivity.DisplayName);
        Assert.Equal("invoke-source", outerActivity.Source.Name);
        Assert.Equal(true, outerActivity.GetTagItem("gen_ai.agent.invocation.root"));
        Assert.Null(nestedActivity.GetTagItem("gen_ai.agent.invocation.root"));
        Assert.Null(outerActivity.GetTagItem("gen_ai.input.messages"));
    }

    [Fact]
    public void StartExecuteTool_UsesStoredParentKeepsBaggageAndHidesContentByDefault()
    {
        using var listener = Listen(AgentTelemetry.DefaultSourceName);
        const string parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        using var activity = new Activity("workflow-activity").Start();
        activity.SetBaggage("tenant", "t1");
        var function = AIFunctionFactory.Create(() => "x", "lookup", "Looks up");
        var input = new ExecuteToolInput("a", "lookup", "call-1", "{}") { TraceParent = parent };

        using (var span = AgentTelemetry.StartExecuteTool(null, function, input))
        {
            var tool = Activity.Current!;
            span.SetError(new InvalidOperationException("boom"));

            Assert.Equal("execute_tool lookup", tool.DisplayName);
            Assert.Equal("b7ad6b7169203331", tool.ParentSpanId.ToString());
            Assert.Equal("t1", tool.GetBaggageItem("tenant"));
            Assert.Equal(ActivityStatusCode.Error, tool.Status);
            Assert.Equal(typeof(InvalidOperationException).FullName, tool.GetTagItem("error.type"));
            Assert.Null(tool.GetTagItem("gen_ai.tool.call.arguments"));
        }

        Assert.Same(activity, Activity.Current);
    }

    [Theory]
    [InlineData(true, "custom")]
    [InlineData(false, null)]
    public void GetChatTelemetrySourceName_HonorsTheWrappersAutoWiring(bool autoWire, string? expected)
    {
        var inner = new ChatClientAgent(new Mock<IChatClient>().Object, name: "a");
#pragma warning disable MAAI001
        using var wrapper = new OpenTelemetryAgent(inner, "custom", autoWire);
#pragma warning restore MAAI001

        Assert.Equal(expected, DaprAgentsBuilder.GetChatTelemetrySourceName(wrapper, inner));
    }

    [Fact]
    public void StartExecuteTool_WithoutAnAgentWrapper_UsesTheInvocationSource()
    {
        using var listener = Listen(AgentTelemetry.DefaultSourceName);
        using var chatClient = new Mock<IChatClient>().Object.AsBuilder().UseOpenTelemetry(sourceName: "chat-only").Build();
        var agent = new ChatClientAgent(chatClient, name: "a");
        var function = AIFunctionFactory.Create(() => "x", "lookup");

        using var span = AgentTelemetry.StartExecuteTool(agent, function, new ExecuteToolInput("a", "lookup", "1", "{}"));

        Assert.Equal(AgentTelemetry.DefaultSourceName, Activity.Current?.Source.Name);
    }

    [Fact]
    public void TryGetAgent_NameAlreadyConfigured_DoesNotCreateAnotherAgent()
    {
        var chatClients = new ChatClientRegistry();
        var services = new ServiceCollection().AddSingleton(chatClients).BuildServiceProvider();
        var registry = new AgentRegistry(services, []);
        var created = 0;
        registry.AddFactory(_ => NewAgent(), "first", "a", services);
        registry.AddFactory(_ => NewAgent(), "second", "a", services);
        var first = registry.Get("a", "first", services);
        chatClients.Register("a", new Mock<IChatClient>().Object, instructions: null, tools: null);

        Assert.Same(first, AgentTelemetry.TryGetAgent(registry, "a", "first", services));
        Assert.Null(AgentTelemetry.TryGetAgent(registry, "a", "second", services));
        Assert.Equal(1, created);

        AIAgent NewAgent()
        {
            created++;
            return new ChatClientAgent(new Mock<IChatClient>().Object, name: "a");
        }
    }

    [Fact]
    public void TryGetAgent_FactoryThrows_LaterLookupStillReportsWhy()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var registry = new AgentRegistry(services, []);
        var failure = new InvalidOperationException("factory broke");
        registry.AddFactory(_ => throw failure, chatClientKey: null, agentName: null, services);

        Assert.Null(AgentTelemetry.TryGetAgent(registry, "a", null, services));

        var error = Assert.Throws<InvalidOperationException>(() => registry.Get("a", services));
        Assert.Same(failure, error.InnerException);
    }

    private static ActivityListener Listen(string sourceName)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
