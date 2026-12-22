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

using Microsoft.Agents.AI;

namespace Diagrid.AI.Microsoft.AgentFramework.Runtime;

/// <summary>
/// Payment sent as an external event to a running <see cref="SessionWorkflow"/> representing
/// a single conversational turn.
/// </summary>
internal sealed record SessionTurnRequest
{
	/// <summary>
	/// The name of the agent to invoke for this turn.
	/// </summary>
	public string AgentName { get; init; } = string.Empty;
	
	/// <summary>
	/// Optional chat client key for keyed agent resolution.
	/// </summary>
	public string? ChatClientKey { get; init; }
	
	/// <summary>
	/// The user message for this turn.
	/// </summary>
	public string? Message { get; init; }

	/// <summary>
	/// A unique correlation ID for this turn, used to match the response in the workflow's
	/// custom status.
	/// </summary>
	public string TurnId { get; init; } = string.Empty;
	
	/// <summary>
	/// Options relevant to performing the agent run operation.
	/// </summary>
	public AgentRunOptions? Options { get; init; }

	/// <summary>
	/// Custom OpenTelemetry baggage values to apply inside workflow activities.
	/// </summary>
	public Dictionary<string, string?>? TelemetryBaggage { get; init; }

	/// <summary>
	/// The <c>traceparent</c> of the turn's <c>invoke_agent</c> span. Raising an event carries no
	/// trace context, so it has to travel in the payload.
	/// </summary>
	public string? TraceParent { get; init; }

	/// <summary>
	/// The <c>tracestate</c> accompanying <see cref="TraceParent"/>.
	/// </summary>
	public string? TraceState { get; init; }
}
