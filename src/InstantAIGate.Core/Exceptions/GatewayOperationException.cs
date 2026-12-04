namespace InstantAIGate.Core.Exceptions;

using InstantAIGate.Core.Dtos.Session;
using System;

/// <summary>
/// Client-facing operational exception reconstructed from a <see cref="GatewayErrorEnvelope"/>.
/// WHY IT DERIVES FROM <see cref="InvalidOperationException"/>: preserves source compatibility for
/// consumers catching <see cref="InvalidOperationException"/> on failed gateway turns while exposing
/// structured <see cref="SessionId"/> and <see cref="ErrorCode"/> properties for deterministic
/// classification and recovery (ADR-0001 G2).
/// </summary>
public sealed class GatewayOperationException : InvalidOperationException
{
    private const string DefaultUnspecifiedMessage = "Gateway returned an unspecified operational error.";

    /// <summary>
    /// Gets the session identifier associated with the error, or <c>null</c> if not session-scoped.
    /// </summary>
    public string? SessionId { get; }

    /// <summary>
    /// Gets the deterministic gateway error classification.
    /// </summary>
    public GatewayErrorCode ErrorCode { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="GatewayOperationException"/> class.
    /// </summary>
    /// <param name="sessionId">The owning session identifier, if any.</param>
    /// <param name="errorCode">The deterministic error code.</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public GatewayOperationException(
        string? sessionId,
        GatewayErrorCode errorCode,
        string message,
        Exception? innerException = null)
        : base(string.IsNullOrWhiteSpace(message) ? DefaultUnspecifiedMessage : message, innerException)
    {
        SessionId = sessionId;
        ErrorCode = errorCode;
    }

    /// <summary>
    /// Creates a <see cref="GatewayOperationException"/> from a received wire envelope.
    /// </summary>
    /// <param name="envelope">The structured error payload received from the gateway hub.</param>
    /// <returns>A typed exception carrying the envelope's session identity, code, and message.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="envelope"/> is <c>null</c>.</exception>
    public static GatewayOperationException FromEnvelope(GatewayErrorEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new GatewayOperationException(envelope.SessionId, envelope.Code, envelope.Message);
    }
}
