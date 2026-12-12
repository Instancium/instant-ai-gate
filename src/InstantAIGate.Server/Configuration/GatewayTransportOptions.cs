namespace InstantAIGate.Server.Configuration;

using System;

/// <summary>
/// Configuration for the SignalR gateway transport layer.
///
/// The effective receive size is always clamped between <see cref="MinReceiveMessageBytes"/>
/// and <see cref="HardReceiveMessageCeilingBytes"/> to preserve the memory-guard property.
/// Parallel invocations per client are clamped to
/// [<see cref="MinParallelInvocationsPerClient"/>, <see cref="MaxParallelInvocationsPerClient"/>]
/// so a client-initiated <c>CancelGeneration</c> RPC is never queued behind an active
/// <c>SendPromptDelta</c> invocation (ADR-0001 G1).
/// </summary>
public sealed record GatewayTransportOptions
{
    /// <summary>
    /// Minimum permitted inbound message size limit (32 KB), matching the SignalR framework default floor.
    /// Values below this floor are raised to prevent accidental frame starvation.
    /// </summary>
    public const int MinReceiveMessageBytes = 32_768;

    /// <summary>
    /// Default inbound message size limit (2 MiB) when unspecified, providing a pragmatic fallback
    /// for small inline Base64 attachments while heavy payloads use HTTP Claim-Check (<c>POST /api/attachments</c>).
    /// </summary>
    public const int DefaultReceiveMessageBytes = 32_768;

    /// <summary>
    /// Hard ceiling that cannot be exceeded regardless of configuration.
    /// 16 MiB is a pragmatic upper bound for base64 multimodal payloads.
    /// </summary>
    public const int HardReceiveMessageCeilingBytes = 16_777_216;

    /// <summary>
    /// Default number of concurrent hub invocations permitted per SignalR client connection.
    /// </summary>
    public const int DefaultParallelInvocationsPerClient = 8;

    /// <summary>
    /// Minimum parallel invocations per client. Enforcing at least 2 guarantees that
    /// <c>CancelGeneration</c> can execute concurrently while <c>SendPromptDelta</c> is in flight.
    /// </summary>
    public const int MinParallelInvocationsPerClient = 2;

    /// <summary>
    /// Hard upper bound on concurrent hub invocations per client to protect server thread-pool
    /// and transport memory budgets from abusive fan-out.
    /// </summary>
    public const int MaxParallelInvocationsPerClient = 64;

    /// <summary>
    /// Requested maximum inbound message size in bytes.
    /// Values at or below zero mean "use <see cref="DefaultReceiveMessageBytes"/>".
    /// </summary>
    public int MaximumReceiveMessageBytes { get; init; }

    /// <summary>
    /// Requested maximum number of concurrent hub method invocations per client connection.
    /// Values at or below zero select <see cref="DefaultParallelInvocationsPerClient"/>.
    /// </summary>
    public int MaximumParallelInvocationsPerClient { get; init; } = DefaultParallelInvocationsPerClient;

    /// <summary>
    /// Propagates server-side exception details to the calling client.
    ///
    /// WHY DEFAULT TRUE: with the framework default (false) every failed admin RPC surfaces
    /// as "Failed to invoke 'X' due to an error on the server." — the dashboard operation
    /// journal then records a failure with no actionable cause, which is indistinguishable
    /// from a dead control. The gateway is an operator-facing, key-authenticated surface,
    /// so diagnostic transparency outweighs message-hiding here.
    /// </summary>
    public bool EnableDetailedErrors { get; init; } = true;

    /// <summary>
    /// Computes the effective maximum receive message size, clamped to
    /// [<see cref="MinReceiveMessageBytes"/>, <see cref="HardReceiveMessageCeilingBytes"/>].
    /// Values at or below zero resolve to <see cref="DefaultReceiveMessageBytes"/>.
    /// Pure function, safe to call repeatedly.
    /// </summary>
    public int GetEffectiveReceiveMessageSize()
    {
        int requested = MaximumReceiveMessageBytes > 0
            ? MaximumReceiveMessageBytes
            : DefaultReceiveMessageBytes;

        return Math.Clamp(requested, MinReceiveMessageBytes, HardReceiveMessageCeilingBytes);
    }

    /// <summary>
    /// Computes the effective maximum parallel hub invocations per client, clamped to
    /// [<see cref="MinParallelInvocationsPerClient"/>, <see cref="MaxParallelInvocationsPerClient"/>].
    /// Values at or below zero resolve to <see cref="DefaultParallelInvocationsPerClient"/>.
    /// Pure function, safe to call repeatedly.
    /// </summary>
    public int GetEffectiveParallelInvocationsPerClient()
    {
        int requested = MaximumParallelInvocationsPerClient > 0
            ? MaximumParallelInvocationsPerClient
            : DefaultParallelInvocationsPerClient;

        return Math.Clamp(requested, MinParallelInvocationsPerClient, MaxParallelInvocationsPerClient);
    }
}