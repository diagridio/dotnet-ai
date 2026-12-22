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

using System.Text.Json;
using Dapr.Workflow;
using Diagrid.AI.Microsoft.AgentFramework.Abstractions;
using Diagrid.AI.Microsoft.AgentFramework.Runtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Diagrid.AI.Microsoft.AgentFramework.Hosting;

/// <summary>
/// Invokes registered agents by scheduling workflow-backed activities.
/// </summary>
public sealed partial class DaprAgentInvoker(DaprWorkflowClient workflowClient, ILoggerFactory loggerFactory, ILogger<DaprAgentInvoker> logger) : IDaprAgentInvoker
{
    private readonly AgentRegistry? _agentRegistry;
    private readonly IServiceProvider? _serviceProvider;

    /// <summary>
    /// Creates an invoker that can describe registered agents on the <c>invoke_agent</c> spans it emits.
    /// </summary>
    /// <param name="workflowClient">The Dapr Workflow client.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="agentRegistry">The registry of agents in this process.</param>
    /// <param name="serviceProvider">The service provider used to create agents.</param>
    public DaprAgentInvoker(
        DaprWorkflowClient workflowClient,
        ILoggerFactory loggerFactory,
        ILogger<DaprAgentInvoker> logger,
        AgentRegistry agentRegistry,
        IServiceProvider serviceProvider) : this(workflowClient, loggerFactory, logger)
    {
        _agentRegistry = agentRegistry;
        _serviceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public IDaprAIAgent GetAgent(string agentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        return new DaprAIAgent(agentName);
    }

    /// <inheritdoc />
    public async Task<AgentResponse> RunAgentAsync(
        IDaprAIAgent agent,
        string? message = null,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default) =>
        await RunAgentAsyncCore(
            agent,
            logger,
            GetChatClientKey(agent),
            null,
            message,
            session,
            options,
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<AgentResponse> RunAgentWithTelemetryBaggageAsync(
        IDaprAIAgent agent,
        IReadOnlyDictionary<string, string?> telemetryBaggage,
        string? message = null,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(telemetryBaggage);

        return await RunAgentAsyncCore(
            agent,
            logger,
            GetChatClientKey(agent),
            AgentTelemetryBaggage.Copy(telemetryBaggage),
            message,
            session,
            options,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<T?> RunAgentAndDeserializeAsync<T>(
        IDaprAIAgent agent,
        ILogger innerLogger,
        string? message = null,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(innerLogger);
        var resp = await RunAgentAsyncCore(
            agent,
            innerLogger,
            GetChatClientKey(agent),
            null,
            message,
            session,
            options,
            cancellationToken).ConfigureAwait(false);

        var text = resp.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            LogAgentEmptyResponse();
            return default;
        }

        text = MarkdownCodeFenceHelper.ExtractJsonPayload(text, innerLogger);

        var typeInfo = AgentJsonResolverAccessor.Resolver.GetTypeInfo<T>() ??
            throw new InvalidOperationException(
                $"No source-generated JsonTypeInfo registered for {typeof(T).FullName}.");

        return JsonSerializer.Deserialize(text, typeInfo);
    }

    /// <inheritdoc />
    public Task<T?> RunAgentAndDeserializeAsync<T>(
        IDaprAIAgent agent,
        string? message = null,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default) =>
        RunAgentAndDeserializeAsync<T>(agent, loggerFactory.CreateLogger<DaprAgentInvoker>(), message, session, options, cancellationToken);

    /// <inheritdoc />
    public Task<T?> RunAgentAndDeserializeAsync<T, TCategory>(
        IDaprAIAgent agent,
        string? message = null,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var innerLogger = loggerFactory.CreateLogger<TCategory>();
        return RunAgentAndDeserializeAsync<T>(agent, innerLogger, message, session, options, cancellationToken);
    }

    private async Task<AgentResponse> RunAgentAsyncCore(
        IDaprAIAgent agent,
        ILogger innerLogger,
        string? chatClientKey,
        Dictionary<string, string?>? telemetryBaggage,
        string? message,
        AgentSession? session,
        AgentRunOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(innerLogger);

        var messageLength = message?.Length ?? 0;
        LogAgentRunning(agent.Name, chatClientKey, messageLength, session is not null, options is not null);
        LogAgentRunningDebug(agent.Name, message);
        
        // Check if this invocation is part of a session
        var sessionInstanceId = session.GetSessionInstanceId();

        AgentResponse response;
        string instanceId;
        string? modelId = null;

        using var invocationSpan = AgentTelemetry.StartInvokeAgent(
            _agentRegistry is null || _serviceProvider is null
                ? null
                : AgentTelemetry.TryGetAgent(_agentRegistry, agent.Name, chatClientKey, _serviceProvider),
            agent.Name,
            sessionInstanceId,
            message);
        using var invocationScope = AgentTelemetry.EnterInvocation();

        try
        {
            if (sessionInstanceId is not null)
            {
                // Session-aware path: raise event on the session workflow
                (response, modelId) = await RunWithSessionAsync(
                    agent,
                    chatClientKey,
                    telemetryBaggage,
                    message,
                    sessionInstanceId,
                    options,
                    invocationSpan,
                    cancellationToken).ConfigureAwait(false);
                instanceId = sessionInstanceId;
            }
            else
            {
                // Stateless path: schedule a standalone workflow (existing behavior)
                (response, instanceId, modelId) =
                    await RunStatelessAsync(agent, chatClientKey, telemetryBaggage, message, session, options, invocationSpan, cancellationToken)
                        .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            invocationSpan.SetError(ex);
            throw;
        }

        invocationSpan.SetResponse(response, modelId);

        var responseLength = response.Text.Length;
        LogAgentResponseInfo(agent.Name, instanceId, responseLength);
        LogAgentResponseDebug(agent.Name, response.Text);
        return response;
    }

    private async Task<(AgentResponse Response, string InstanceId, string? ModelId)> RunStatelessAsync(
        IDaprAIAgent agent,
        string? chatClientKey,
        Dictionary<string, string?>? telemetryBaggage,
        string? message,
        AgentSession? session,
        AgentRunOptions? options,
        AgentTelemetry.InvocationSpan invocationSpan,
        CancellationToken cancellationToken)
    {
        var invocation = new DaprAgentInvocation(agent.Name, message, session, options)
        {
            ChatClientKey = chatClientKey,
            TelemetryBaggage = telemetryBaggage,
            TraceParent = invocationSpan.TraceParent,
            TraceState = invocationSpan.TraceState
        };

        var instanceId = await workflowClient.ScheduleNewWorkflowAsync(
            name: nameof(AgentRunWorkflow),
            instanceId: null,
            input: invocation,
            startTime: null,
            cancellation: cancellationToken).ConfigureAwait(false);

        var state = await workflowClient.WaitForWorkflowCompletionAsync(
            instanceId, cancellation: cancellationToken).ConfigureAwait(false);

        if (state.RuntimeStatus != WorkflowRuntimeStatus.Completed)
        {
            var failure = state.FailureDetails;
            throw new InvalidOperationException(
                $"Agent workflow '{instanceId}' completed with status '{state.RuntimeStatus}'. {failure?.ErrorMessage}");
        }

        var result = state.ReadOutputAs<AgentRunResult>() ??
                     throw new InvalidOperationException(
                         $"Agent workflow '{instanceId}' completed without a response.");
        return (result.Response, instanceId, result.ModelId);
    }

    private async Task<(AgentResponse Response, string? ModelId)> RunWithSessionAsync(
        IDaprAIAgent agent,
        string? chatClientKey,
        Dictionary<string, string?>? telemetryBaggage,
        string? message,
        string sessionInstanceId,
        AgentRunOptions? agentRunOptions,
        AgentTelemetry.InvocationSpan invocationSpan,
        CancellationToken cancellationToken)
    {
        var turnId = Guid.NewGuid().ToString("N");

        LogSessionTurnStart(agent.Name, sessionInstanceId, turnId);
        
        // Send the turn request as an external event to the session workflow
        await workflowClient.RaiseEventAsync(
            instanceId: sessionInstanceId,
            eventName: SessionWorkflow.TurnEventName,
            eventPayload: new SessionTurnRequest
            {
                AgentName = agent.Name,
                ChatClientKey = chatClientKey,
                Message = message,
                TurnId = turnId,
                Options = agentRunOptions,
                TelemetryBaggage = telemetryBaggage,
                TraceParent = invocationSpan.TraceParent,
                TraceState = invocationSpan.TraceState
            },
            cancellation: cancellationToken).ConfigureAwait(false);
        
        // Poll the session workflow's custom status until our turn completes
        return await PollForTurnCompletionAsync(sessionInstanceId, turnId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(AgentResponse Response, string? ModelId)> PollForTurnCompletionAsync(
        string sessionInstanceId,
        string turnId,
        CancellationToken cancellationToken)
    {
        // Poll interval and timeout for waiting on session turn completion
        const int pollIntervalMs = 250;
        var timeout = TimeSpan.FromMinutes(10);
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var state = await workflowClient.GetWorkflowStateAsync(sessionInstanceId, cancellation: cancellationToken)
                .ConfigureAwait(false);

            if (state?.RuntimeStatus is WorkflowRuntimeStatus.Failed or WorkflowRuntimeStatus.Terminated)
            {
                throw new InvalidOperationException(
                    $"Session workflow '{sessionInstanceId}' is in status '{state.RuntimeStatus}'. {state.FailureDetails?.ErrorMessage}");
            }
            
            // Check if the custom status has our turn's response
            var turnStatus = state?.ReadCustomStatusAs<SessionTurnStatus>();
            if (turnStatus?.TurnId == turnId)
            {
                if (!turnStatus.Success)
                {
                    throw new InvalidOperationException($"Session turn '{turnId}' failed: {turnStatus.Error}");
                }

                var response = new AgentResponse(new ChatMessage(ChatRole.Assistant, turnStatus.ResponseText ?? string.Empty))
                {
                    ResponseId = turnStatus.ResponseId,
                    FinishReason = turnStatus.FinishReason is { } reason ? new ChatFinishReason(reason) : null,
                    Usage = turnStatus.InputTokenCount is null && turnStatus.OutputTokenCount is null
                        ? null
                        : new UsageDetails
                        {
                            InputTokenCount = turnStatus.InputTokenCount,
                            OutputTokenCount = turnStatus.OutputTokenCount,
                            TotalTokenCount = (turnStatus.InputTokenCount ?? 0) + (turnStatus.OutputTokenCount ?? 0)
                        }
                };
                return (response, turnStatus.ModelId);
            }

            await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Timed out waiting for session turn '{turnId}' to complete on session '{sessionInstanceId}'.");
    }

    private static string? GetChatClientKey(IDaprAIAgent agent) =>
        agent is DaprAIAgent daprAgent ? daprAgent.ChatClientKey : null;

    [LoggerMessage(LogLevel.Information,
        "Running agent '{AgentName}' (chat client key '{ChatClientKey}', message length {MessageLength}, has session {HasSession}, has options {HasOptions})")]
    private partial void LogAgentRunning(
        string agentName,
        string? chatClientKey,
        int messageLength,
        bool hasSession,
        bool hasOptions);

    [LoggerMessage(LogLevel.Debug, "Running agent '{AgentName}' with message '{Message}'")]
    private partial void LogAgentRunningDebug(string agentName, string? message);

    [LoggerMessage(LogLevel.Information,
        "Agent '{AgentName}' completed workflow '{InstanceId}' with response length {ResponseLength}")]
    private partial void LogAgentResponseInfo(string agentName, string instanceId, int responseLength);

    [LoggerMessage(LogLevel.Debug, "Agent '{AgentName}' response text: '{ResponseText}'")]
    private partial void LogAgentResponseDebug(string agentName, string? responseText);

    [LoggerMessage(LogLevel.Warning, "The agent didn't respond with a text value")]
    private partial void LogAgentEmptyResponse();
    
    [LoggerMessage(LogLevel.Information, "Starting session turn for agent '{AgentName}' on session '{SessionInstanceId}' (turn ID '{TurnId}')")]
    private partial void LogSessionTurnStart(string agentName, string sessionInstanceId, string turnId);
}
