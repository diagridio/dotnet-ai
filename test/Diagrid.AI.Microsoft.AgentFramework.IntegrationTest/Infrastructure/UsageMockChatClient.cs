// Copyright (c) 2026-present Diagrid Inc
//
// Licensed under the Business Source License 1.1 (BSL 1.1).

using Microsoft.Extensions.AI;

namespace Diagrid.AI.Microsoft.AgentFramework.IntegrationTest.Infrastructure;

/// <summary>
/// <see cref="ToolCallMockChatClient"/> with token usage on every response.
/// </summary>
internal sealed class UsageMockChatClient : DelegatingChatClient
{
    internal const string AgentName = "TracedAgent";

    public UsageMockChatClient() : base(new ToolCallMockChatClient())
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        response.Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 };
        return response;
    }
}
