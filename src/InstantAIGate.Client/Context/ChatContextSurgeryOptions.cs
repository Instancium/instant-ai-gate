namespace InstantAIGate.Client.Context;

using System;
using InstantAIGate.Client.Chat;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Caller-supplied domain inputs for context surgery, keeping prompt construction and the
/// system prefix out of the SDK.
/// WHY PROMPT FACTORIES LIVE HERE: the SDK owns only KV-cache mechanics and Map-Reduce
/// orchestration; the wording of distillation prompts and the content of the system prefix are
/// the consumer's domain and must not leak into the transport library.
/// </summary>
public sealed record ChatContextSurgeryOptions
{
    /// <summary>
    /// Gets the system prefix message re-warmed into a fresh session after Compact distills the
    /// conversation. Trim and Nuke preserve or destroy the existing prefix in place and do not
    /// require this value.
    /// </summary>
    public required ChatMessage PrefixMessage { get; init; }

    /// <summary>
    /// Gets the factory building per-chunk distillation prompts from the retained conversation
    /// text during Compact.
    /// </summary>
    public required Func<string, ChatMessage> DistillPromptFactory { get; init; }

    /// <summary>
    /// Gets the factory building the final prompt that produces the compacted summary from the
    /// aggregated distillation notes.
    /// </summary>
    public required Func<string, ChatMessage> FinalPromptFactory { get; init; }

    /// <summary>
    /// Gets the maximum aggregated summary length before hierarchical tree reduction engages
    /// during Compact. Defaults to 6000, mirroring <see cref="ChatMapReduceRequest"/>.
    /// </summary>
    public int MaxAggregatedChars { get; init; } = 6000;

    /// <summary>
    /// Gets the number of partial summaries compressed per intermediate reduction turn during
    /// Compact. Must be at least 2. Defaults to 3.
    /// </summary>
    public int ReduceGroupSize { get; init; } = 3;

    /// <summary>
    /// Gets the maximum attempts per buffered turn when the gateway session is lost during
    /// Compact. Must be at least 1. Defaults to 2.
    /// </summary>
    public int MaxTurnAttempts { get; init; } = 2;

    /// <summary>
    /// Gets an optional progress sink for the Compact Map-Reduce pipeline.
    /// </summary>
    public IProgress<MapReduceProgress>? Progress { get; init; }

    /// <summary>
    /// Validates the domain inputs so a misconfigured Compact fails fast before mutating the
    /// session, rather than corrupting context mid-operation.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when a required prompt factory or the prefix message is missing, or a numeric
    /// option is out of range.
    /// </exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(PrefixMessage);
        ArgumentNullException.ThrowIfNull(DistillPromptFactory);
        ArgumentNullException.ThrowIfNull(FinalPromptFactory);

        if (MaxAggregatedChars < 1)
        {
            throw new InvalidOperationException("ChatContextSurgeryOptions.MaxAggregatedChars must be positive.");
        }

        if (ReduceGroupSize < 2)
        {
            throw new InvalidOperationException("ChatContextSurgeryOptions.ReduceGroupSize must be at least 2.");
        }

        if (MaxTurnAttempts < 1)
        {
            throw new InvalidOperationException("ChatContextSurgeryOptions.MaxTurnAttempts must be at least 1.");
        }
    }
}
