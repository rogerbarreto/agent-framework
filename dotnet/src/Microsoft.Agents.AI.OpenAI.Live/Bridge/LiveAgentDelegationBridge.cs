// Copyright (c) Microsoft. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Shared.DiagnosticIds;
using Microsoft.Shared.Diagnostics;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Bridges a GPT-Live <see cref="LiveSessionConnection"/> (primary WebSocket or sideband <c>/attach</c>)
/// to an Agent Framework <see cref="AIAgent"/> using GPT-Live client delegation (<c>delegation.type = "client"</c>).
/// </summary>
/// <remarks>
/// The bridge accumulates full-duplex caller and assistant transcripts, invokes <see cref="AIAgent.RunStreamingAsync(IEnumerable{ChatMessage}, AgentSession?, AgentRunOptions?, CancellationToken)"/>
/// on each <c>session.delegation.created</c> event while maintaining a single <see cref="AgentSession"/> for the
/// lifetime of the Live call, and feeds progress (<c>session.thinking.append</c>) and final answers
/// (<c>session.commentary.append</c>) back to GPT-Live.
/// </remarks>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed partial class LiveAgentDelegationBridge
{
    private const int MaxSeenEventIds = 2048;

    private readonly LiveSessionConnection _connection;
    private readonly AIAgent _agent;
    private readonly LiveAgentDelegationBridgeOptions _options;
    private readonly Lock _sessionInitLock = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeDelegations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _delegationTasks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenEventIdOrder = new();
    private Task<AgentSession>? _agentSessionTask;

    /// <summary>
    /// Initializes a new instance of <see cref="LiveAgentDelegationBridge"/>.
    /// </summary>
    /// <param name="connection">An open primary or sideband GPT-Live WebSocket connection.</param>
    /// <param name="agent">The Agent Framework <see cref="AIAgent"/> that executes delegated tasks.</param>
    /// <param name="session">Optional pre-existing <see cref="AgentSession"/>; if omitted, one is lazily created on first delegation.</param>
    /// <param name="options">Optional bridge behavior settings.</param>
    /// <param name="transcriptAccumulator">Optional shared <see cref="LiveTranscriptAccumulator"/>.</param>
    public LiveAgentDelegationBridge(
        LiveSessionConnection connection,
        AIAgent agent,
        AgentSession? session = null,
        LiveAgentDelegationBridgeOptions? options = null,
        LiveTranscriptAccumulator? transcriptAccumulator = null)
    {
        this._connection = Throw.IfNull(connection);
        this._agent = Throw.IfNull(agent);
        this.AgentSession = session;
        this._options = options ?? new LiveAgentDelegationBridgeOptions();
        this.Transcripts = transcriptAccumulator ?? new LiveTranscriptAccumulator();
    }

    /// <summary>Gets the Live session ID once observed from <c>session.started</c>.</summary>
    public string? LiveSessionId { get; private set; }

    /// <summary>Gets the underlying <see cref="LiveTranscriptAccumulator"/>.</summary>
    public LiveTranscriptAccumulator Transcripts { get; }

    /// <summary>Gets the <see cref="AgentSession"/> currently bound to this Live session, if created.</summary>
    public AgentSession? AgentSession { get; private set; }

    /// <summary>
    /// Runs the Live event receive loop and dispatches client delegations to the configured <see cref="AIAgent"/>
    /// until <c>session.closed</c> is received, the socket closes, or <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            await foreach (LiveServerEvent serverEvent in this._connection.ReceiveEventsAsync(loopCts.Token).ConfigureAwait(false))
            {
                // Sideband sockets replay the preceding 3 seconds with original event_ids; deduplicate so reconnections
                // never execute the same client delegation twice.
                if (!this.TryRecordEventId(serverEvent.EventId))
                {
                    continue;
                }

                if (this._options.OnEventObserved is not null)
                {
                    await this._options.OnEventObserved(serverEvent, loopCts.Token).ConfigureAwait(false);
                }

                switch (serverEvent)
                {
                    case LiveSessionStartedEvent started:
                        this.LiveSessionId = started.SessionId;
                        break;

                    case LiveInputTranscriptDeltaEvent inputDelta:
                        this.Transcripts.AppendUserDelta(inputDelta.Delta, inputDelta.StartMs, inputDelta.EndMs);
                        break;

                    case LiveOutputTranscriptDeltaEvent outputDelta:
                        this.Transcripts.AppendAssistantDelta(outputDelta.Delta, outputDelta.StartMs, outputDelta.EndMs);
                        break;

                    case LiveDelegationCreatedEvent delegation when IsClientDelegation(delegation):
                        this.StartClientDelegation(delegation, loopCts.Token);
                        break;

                    case LiveSessionClosedEvent:
                        return;
                }
            }
        }
        finally
        {
            foreach (CancellationTokenSource cts in this._activeDelegations.Values)
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }

            if (!this._delegationTasks.IsEmpty)
            {
                try
                {
                    await Task.WhenAll(this._delegationTasks.Values).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown cancellation.
                }
            }
        }
    }

    private void StartClientDelegation(LiveDelegationCreatedEvent delegation, CancellationToken loopToken)
    {
        if (this._options.CancelPreviousDelegationOnNewDelegation)
        {
            foreach (KeyValuePair<string, CancellationTokenSource> active in this._activeDelegations)
            {
                if (!string.Equals(active.Key, delegation.DelegationId, StringComparison.Ordinal))
                {
                    active.Value.Cancel();
                }
            }
        }

        IReadOnlyList<ChatMessage> pendingMessages = this.Transcripts.DrainPendingMessages(
            this._options.IncludeAssistantSpeechInDelegationInput);

        if (pendingMessages.Count == 0)
        {
            IReadOnlyList<ChatMessage> history = this.Transcripts.GetHistorySnapshot(
                this._options.IncludeAssistantSpeechInDelegationInput);
            pendingMessages = history.Count > 0
                ? [history[^1]]
                : [new ChatMessage(ChatRole.User, "The caller requested backend assistance via voice.")];
        }

        CancellationTokenSource delegationCts = CancellationTokenSource.CreateLinkedTokenSource(loopToken);
        if (!this._activeDelegations.TryAdd(delegation.DelegationId, delegationCts))
        {
            delegationCts.Dispose();
            return;
        }

        this._delegationTasks[delegation.DelegationId] = this.ExecuteDelegationAsync(delegation, pendingMessages, delegationCts.Token);
    }

    private async Task ExecuteDelegationAsync(
        LiveDelegationCreatedEvent delegation,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken ct)
    {
        try
        {
            AgentSession session = await this.GetOrCreateAgentSessionAsync(ct).ConfigureAwait(false);
            AgentRunOptions? runOptions = this._options.RunOptionsFactory?.Invoke(delegation);

            StringBuilder commentaryBuffer = new();
            HashSet<string> announcedToolCalls = new(StringComparer.Ordinal);

            await foreach (AgentResponseUpdate update in this._agent.RunStreamingAsync(messages, session, runOptions, ct).ConfigureAwait(false))
            {
                if (this._options.SendThinkingOnToolCalls)
                {
                    foreach (AIContent content in update.Contents)
                    {
                        if (content is FunctionCallContent toolCall &&
                            !string.IsNullOrWhiteSpace(toolCall.Name) &&
                            announcedToolCalls.Add(toolCall.CallId ?? toolCall.Name))
                        {
                            await this._connection.AppendThinkingAsync(
                                $"Running tool '{toolCall.Name}'.",
                                delegation.DelegationId,
                                cancellationToken: ct).ConfigureAwait(false);
                        }
                    }
                }

                if (!string.IsNullOrEmpty(update.Text))
                {
                    commentaryBuffer.Append(update.Text);
                }
            }

            string finalCommentary = commentaryBuffer.ToString().Trim();
            if (!string.IsNullOrEmpty(finalCommentary))
            {
                foreach (string chunk in ChunkText(finalCommentary, Math.Max(100, this._options.MaxCommentaryCharactersPerChunk)))
                {
                    await this._connection.AppendCommentaryAsync(
                        chunk,
                        delegation.DelegationId,
                        cancellationToken: ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal cancellation during shutdown or explicit superseding delegation.
        }
        catch (Exception ex)
        {
            if (this._options.Logger is { } logger)
            {
                LogDelegationFailed(logger, delegation.DelegationId, ex);
            }

            if (this._options.OnDelegationError is not null)
            {
                await this._options.OnDelegationError(delegation, ex, CancellationToken.None).ConfigureAwait(false);
            }

            try
            {
                await this._connection.AppendThinkingAsync(
                    "The backend agent encountered an error while handling the request. Ask the caller if they would like to try again.",
                    delegation.DelegationId,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception sendEx)
            {
                // Socket may already be closed; log at debug level so we never mask the original delegation error.
                if (this._options.Logger is { } debugLogger)
                {
                    LogUnableToReportDelegationFailure(debugLogger, delegation.DelegationId, sendEx);
                }
            }
        }
        finally
        {
            if (this._activeDelegations.TryRemove(delegation.DelegationId, out CancellationTokenSource? removedCts))
            {
                removedCts.Dispose();
            }

            this._delegationTasks.TryRemove(delegation.DelegationId, out _);
        }
    }

    private async Task<AgentSession> GetOrCreateAgentSessionAsync(CancellationToken cancellationToken)
    {
        if (this.AgentSession is { } existing)
        {
            return existing;
        }

        Task<AgentSession> initTask;
        lock (this._sessionInitLock)
        {
            this._agentSessionTask ??= this.CreateAndCacheSessionAsync(cancellationToken);
            initTask = this._agentSessionTask;
        }

        return await initTask.ConfigureAwait(false);
    }

    private async Task<AgentSession> CreateAndCacheSessionAsync(CancellationToken cancellationToken)
    {
        try
        {
            AgentSession created = await this._agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
            this.AgentSession = created;
            return created;
        }
        catch
        {
            // Clear the failed initialization task so a subsequent delegation can retry creating the session.
            lock (this._sessionInitLock)
            {
                this._agentSessionTask = null;
            }

            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Delegated AIAgent execution failed for delegation {DelegationId}.")]
    private static partial void LogDelegationFailed(ILogger logger, string delegationId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Unable to report delegation failure to Live session for {DelegationId}.")]
    private static partial void LogUnableToReportDelegationFailure(ILogger logger, string delegationId, Exception exception);

    private bool TryRecordEventId(string? eventId)
    {
        if (string.IsNullOrEmpty(eventId))
        {
            return true;
        }

        if (!this._seenEventIds.Add(eventId))
        {
            return false;
        }

        this._seenEventIdOrder.Enqueue(eventId);
        while (this._seenEventIdOrder.Count > MaxSeenEventIds)
        {
            string oldest = this._seenEventIdOrder.Dequeue();
            this._seenEventIds.Remove(oldest);
        }

        return true;
    }

    private static bool IsClientDelegation(LiveDelegationCreatedEvent delegation)
        => string.IsNullOrEmpty(delegation.Target) ||
           string.Equals(delegation.Target, "client", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<string> ChunkText(string text, int maxChunkLength)
    {
        if (text.Length <= maxChunkLength)
        {
            yield return text;
            yield break;
        }

        int offset = 0;
        while (offset < text.Length)
        {
            int remaining = text.Length - offset;
            if (remaining <= maxChunkLength)
            {
                yield return text.Substring(offset).Trim();
                yield break;
            }

            // Prefer splitting on a sentence or whitespace boundary so GPT-Live receives coherent phrases.
            int splitAt = text.LastIndexOfAny(['.', '!', '?', '\n', ' '], offset + maxChunkLength - 1, maxChunkLength / 2);
            int length = splitAt > offset ? (splitAt - offset + 1) : maxChunkLength;
            string piece = text.Substring(offset, length).Trim();
            if (!string.IsNullOrEmpty(piece))
            {
                yield return piece;
            }

            offset += length;
        }
    }
}
