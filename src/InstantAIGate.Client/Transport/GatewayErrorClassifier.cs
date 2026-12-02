namespace InstantAIGate.Client.Transport;

using System;
using System.IO;
using InstantAIGate.Client.Context;

/// <summary>
/// Single source of truth for classifying gateway failures that justify recreating a session
/// and retrying a buffered turn.
/// WHY A DEDICATED COMPONENT: recovery decisions were previously inlined in ChatMapReduceClient,
/// which made the heuristic invisible to other capability clients and impossible to test in
/// isolation. Centralizing it keeps every client's retry policy identical and gives the upcoming
/// structured error envelope (G2) exactly one place to replace the substring matching.
/// WHY SUBSTRINGS REMAIN: the current wire contract reports JoinSession/RollbackSession domain
/// failures as a bare ReceiveError string with no session id and no error code, so message
/// inspection is the only available signal. This is a documented stopgap, not a design choice.
/// </summary>
internal static class GatewayErrorClassifier
{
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
}
