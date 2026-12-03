namespace InstantAIGate.Client.Transport;

using System;
using System.IO;
using InstantAIGate.Client.Context;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Single source of truth for classifying gateway failures that justify an automatic retry.
/// WHY A DEDICATED COMPONENT: recovery decisions were previously inlined in ChatMapReduceClient,
/// which made the heuristic invisible to other capability clients and impossible to test in
/// isolation. Centralizing it keeps every client's retry policy identical and gives the upcoming
/// structured error envelope (G2) exactly one place to replace the substring matching.
/// WHY SUBSTRINGS REMAIN: the current wire contract reports domain failures as bare strings with
/// no error code, so message inspection is the only available signal. This is a documented
/// stopgap, not a design choice.
/// </summary>
internal static class GatewayErrorClassifier
{
    /// <summary>
    /// Marker emitted by the gateway queue when it rejects a request at capacity.
    /// WHY A MESSAGE MARKER: the hub wraps QueueFullException into a HubException for embedding
    /// RPCs, erasing the exception type before it reaches the client (G2).
    /// </summary>
    private const string CapacityMarker = "maximum capacity";

    /// <summary>
    /// Determines whether a failed turn can be safely retried after recreating the session and
    /// re-warming its KV-cache prefix.
    /// </summary>
    /// <param name="exception">The failure observed by a chat or pipeline turn.</param>
    /// <returns>
    /// <c>true</c> for session-loss conditions (integrity latch, transport-level session closure,
    /// or the gateway's "session not active / not found" domain errors); <c>false</c> for
    /// content-level failures (context overflow, payload rejection) and cancellations, which
    /// must surface to the caller instead of triggering a silent retry.
    /// </returns>
    internal static bool IsRecoverableSessionError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception is GatewaySessionLostException or IOException
            || (exception is InvalidOperationException
                && (exception.Message.Contains("not active", StringComparison.OrdinalIgnoreCase)
                    || exception.Message.Contains("was not found", StringComparison.OrdinalIgnoreCase)));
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

        return exception is HubException or InvalidOperationException
            && exception.Message.Contains(CapacityMarker, StringComparison.OrdinalIgnoreCase);
    }
}
