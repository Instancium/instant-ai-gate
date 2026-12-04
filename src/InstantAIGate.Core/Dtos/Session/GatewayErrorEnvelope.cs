namespace InstantAIGate.Core.Dtos.Session;

using InstantAIGate.Core.Exceptions;

/// <summary>
/// Wire-safe, session-addressed operational error payload pushed via SignalR <c>ReceiveError</c>.
/// WHY: carries both the owning <paramref name="SessionId"/> (allowing multiple concurrent sessions
/// on one connection to route errors without cross-faulting) and a deterministic
/// <paramref name="Code"/> (eliminating substring-based retry classification, ADR-0001 G2).
/// Contains only primitive/enum members so System.Text.Json serialization cannot fail mid-frame.
/// </summary>
/// <param name="SessionId">
/// Identifier of the session that caused the failure, or <c>null</c> for connection-wide failures.
/// </param>
/// <param name="Code">Deterministic classification of the operational error.</param>
/// <param name="Message">Human-readable diagnostic description for logs and operator surfaces.</param>
public sealed record GatewayErrorEnvelope(
    string? SessionId,
    GatewayErrorCode Code,
    string Message)
{
    /// <summary>
    /// Converts this wire envelope into a typed <see cref="GatewayOperationException"/>.
    /// </summary>
    /// <returns>A new <see cref="GatewayOperationException"/> preserving session identity, code, and message.</returns>
    public GatewayOperationException ToException() => GatewayOperationException.FromEnvelope(this);
}
