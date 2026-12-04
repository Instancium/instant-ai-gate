namespace InstantAIGate.Client.Transport;

using System;
using System.IO;
using InstantAIGate.Client.Context;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Single source of truth for classifying gateway failures that justify an automatic retry.
/// WHY A DEDICATED COMPONENT: centralizing recovery policy keeps every capability client
/// consistent and relies on deterministic <see cref="GatewayErrorCode"/> values carried by
/// <see cref="GatewayOperationException"/> (ADR-0001 G2) instead of brittle substring heuristics.
/// </summary>
internal static class GatewayErrorClassifier
{
    /// <summary>
    /// Marker emitted by the gateway queue when an embedding RPC wraps <see cref="QueueFullException"/>
    /// into a <see cref="HubException"/> (embedding RPCs fault directly instead of pushing
    /// <see cref="GatewayErrorEnvelope"/> via <c>ReceiveError</c>).
    /// </summary>
    private const string CapacityMarker = "maximum capacity";

    /// <summary>
    /// Determines whether a failed turn can be safely retried after recreating the session and
    /// re-warming its KV-cache prefix.
    /// </summary>
    /// <param name="exception">The failure observed by a chat or pipeline turn.</param>
    /// <returns>
    /// <c>true</c> for session-loss conditions (integrity latch, transport-level session closure,
    /// or <see cref="GatewayOperationException"/> with <see cref="GatewayErrorCode.SessionNotFound"/>);
    /// <c>false</c> for content-level failures, other operational error codes, and cancellations.
    /// </returns>
    internal static bool IsRecoverableSessionError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is GatewaySessionLostException or IOException
            || exception is GatewayOperationException { ErrorCode: GatewayErrorCode.SessionNotFound };
    }

    /// <summary>
    /// Determines whether a failure represents transient queue capacity exhaustion, which is safe
    /// to retry with backoff because the request was rejected before any work was performed.
    /// WHY SEPARATE FROM SESSION LOSS: capacity rejection must never recreate a session or discard
    /// accumulated results; it only needs to wait for a free execution slot.
    /// </summary>
    /// <param name="exception">The failure observed by an embedding or inference request.</param>
    /// <returns><c>true</c> when the gateway reported queue saturation; otherwise <c>false</c>.</returns>
    internal static bool IsTransientCapacityError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is QueueFullException)
        {
            return true;
        }

        if (exception is GatewayOperationException { ErrorCode: GatewayErrorCode.QueueFull })
        {
            return true;
        }

        return exception is HubException
            && exception.Message.Contains(CapacityMarker, StringComparison.OrdinalIgnoreCase);
    }
}
