// Copyright (c) Microsoft. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Shared.DiagnosticIds;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// Thread-safe accumulator for full-duplex GPT-Live transcript fragments (<c>session.input_transcript.delta</c>
/// and <c>session.output_transcript.delta</c>), converting them into ordered <see cref="ChatMessage"/> inputs
/// when GPT-Live triggers client delegation.
/// </summary>
[Experimental(DiagnosticIds.Experiments.AgentsAIExperiments)]
public sealed class LiveTranscriptAccumulator
{
    private readonly Lock _syncLock = new();
    private readonly List<TranscriptSegment> _pending = [];
    private readonly List<TranscriptSegment> _history = [];

    /// <summary>
    /// Appends a caller speech fragment from <c>session.input_transcript.delta</c>.
    /// </summary>
    public void AppendUserDelta(string delta, long? startMs = null, long? endMs = null)
        => this.AppendSegment(ChatRole.User, delta, startMs, endMs);

    /// <summary>
    /// Appends an assistant speech fragment from <c>session.output_transcript.delta</c>.
    /// </summary>
    public void AppendAssistantDelta(string delta, long? startMs = null, long? endMs = null)
        => this.AppendSegment(ChatRole.Assistant, delta, startMs, endMs);

    /// <summary>
    /// Drains all transcript segments received since the last call into coalesced <see cref="ChatMessage"/> instances.
    /// </summary>
    /// <param name="includeAssistantSpeech">
    /// When <see langword="true"/>, includes the Live voice model's spoken output alongside caller speech so the
    /// delegated <see cref="AIAgent"/> sees what the voice model already said aloud.
    /// </param>
    public IReadOnlyList<ChatMessage> DrainPendingMessages(bool includeAssistantSpeech = true)
    {
        lock (this._syncLock)
        {
            if (this._pending.Count == 0)
            {
                return [];
            }

            List<ChatMessage> messages = CoalesceSegments(this._pending, includeAssistantSpeech);
            this._pending.Clear();
            return messages;
        }
    }

    /// <summary>
    /// Returns a coalesced snapshot of the full conversation transcript collected so far without draining pending items.
    /// </summary>
    public IReadOnlyList<ChatMessage> GetHistorySnapshot(bool includeAssistantSpeech = true)
    {
        lock (this._syncLock)
        {
            return CoalesceSegments(this._history, includeAssistantSpeech);
        }
    }

    private void AppendSegment(ChatRole role, string delta, long? startMs, long? endMs)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        lock (this._syncLock)
        {
            TranscriptSegment segment = new(role, delta, startMs, endMs, this._history.Count);
            this._pending.Add(segment);
            this._history.Add(segment);
        }
    }

    private static List<ChatMessage> CoalesceSegments(List<TranscriptSegment> segments, bool includeAssistantSpeech)
    {
        // Order by timeline start_ms when provided so full-duplex interleaved packets reconstruct in spoken order;
        // fall back to arrival sequence when timestamps are absent or equal.
        List<TranscriptSegment> ordered = [.. segments];
        ordered.Sort(static (a, b) =>
        {
            if (a.StartMs.HasValue && b.StartMs.HasValue)
            {
                int timeCompare = a.StartMs.Value.CompareTo(b.StartMs.Value);
                if (timeCompare != 0)
                {
                    return timeCompare;
                }
            }

            return a.Sequence.CompareTo(b.Sequence);
        });

        List<ChatMessage> result = [];
        ChatRole? currentRole = null;
        StringBuilder buffer = new();

        foreach (TranscriptSegment seg in ordered)
        {
            if (!includeAssistantSpeech && seg.Role == ChatRole.Assistant)
            {
                continue;
            }

            if (currentRole is not null && currentRole != seg.Role)
            {
                Flush(result, currentRole.Value, buffer);
            }

            currentRole = seg.Role;
            buffer.Append(seg.Delta);
        }

        if (currentRole is not null)
        {
            Flush(result, currentRole.Value, buffer);
        }

        return result;
    }

    private static void Flush(List<ChatMessage> target, ChatRole role, StringBuilder buffer)
    {
        string text = buffer.ToString().Trim();
        buffer.Clear();
        if (!string.IsNullOrEmpty(text))
        {
            target.Add(new ChatMessage(role, text));
        }
    }

    private readonly record struct TranscriptSegment(ChatRole Role, string Delta, long? StartMs, long? EndMs, int Sequence);
}
