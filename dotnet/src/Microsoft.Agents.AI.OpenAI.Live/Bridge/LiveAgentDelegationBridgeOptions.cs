// Copyright (c) Microsoft. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Shared.DiagnosticIds;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Options controlling how <see cref="LiveAgentDelegationBridge"/> translates GPT-Live client delegations
/// into <see cref="AIAgent"/> runs and injects updates back into the Live session.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveAgentDelegationBridgeOptions
{
    /// <summary>
    /// Gets or sets whether the bridge includes GPT-Live's own spoken output transcript deltas
    /// alongside caller speech when invoking the delegated <see cref="AIAgent"/>. Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeAssistantSpeechInDelegationInput { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the bridge sends a silent <c>session.thinking.append</c> progress note whenever
    /// the delegated <see cref="AIAgent"/> invokes a function tool. Defaults to <see langword="true"/>.
    /// </summary>
    public bool SendThinkingOnToolCalls { get; set; } = true;

    /// <summary>
    /// Gets or sets whether starting a new client delegation cancels any previously running delegation task.
    /// Defaults to <see langword="false"/> to match GPT-Live's full-duplex model where overlapping speech does not
    /// blindly abort backend work.
    /// </summary>
    public bool CancelPreviousDelegationOnNewDelegation { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of characters sent in a single <c>session.commentary.append</c> chunk
    /// to stay safely within GPT-Live's 500-token context-append limit. Defaults to <c>1400</c>.
    /// </summary>
    public int MaxCommentaryCharactersPerChunk { get; set; } = 1400;

    /// <summary>
    /// Gets or sets an optional factory to produce per-delegation <see cref="AgentRunOptions"/>.
    /// </summary>
    public Func<LiveDelegationCreatedEvent, AgentRunOptions?>? RunOptionsFactory { get; set; }

    /// <summary>
    /// Gets or sets an optional callback invoked for every received <see cref="LiveServerEvent"/>.
    /// </summary>
    public Func<LiveServerEvent, CancellationToken, ValueTask>? OnEventObserved { get; set; }

    /// <summary>
    /// Gets or sets an optional callback invoked when a delegated <see cref="AIAgent"/> execution fails.
    /// </summary>
    public Func<LiveDelegationCreatedEvent, Exception, CancellationToken, ValueTask>? OnDelegationError { get; set; }

    /// <summary>
    /// Gets or sets an optional logger for diagnostics.
    /// </summary>
    public ILogger? Logger { get; set; }
}
