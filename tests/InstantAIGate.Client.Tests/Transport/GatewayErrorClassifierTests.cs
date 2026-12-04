namespace InstantAIGate.Client.Tests.Transport;

using System;
using System.IO;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Unit tests for the centralized retry classifier (ADR-0001 G2).
/// Verifies deterministic classification by <see cref="GatewayErrorCode"/> on
/// <see cref="GatewayOperationException"/> and confirms that bare-string
/// <see cref="InvalidOperationException"/> substring heuristics are no longer relied upon.
/// </summary>
public sealed class GatewayErrorClassifierTests
{
    [Fact]
    public void IsRecoverableSessionError_SessionLostException_IsRecoverable()
    {
        var exception = new GatewaySessionLostException("session-1", "rollback verification failed");
        Assert.True(GatewayErrorClassifier.IsRecoverableSessionError(exception));
    }

    [Fact]
    public void IsRecoverableSessionError_IOException_IsRecoverable()
    {
        Assert.True(GatewayErrorClassifier.IsRecoverableSessionError(
            new IOException("SignalR connection closed while streaming inference tokens.")));
    }

    [Fact]
    public void IsRecoverableSessionError_GatewayOperationSessionNotFound_IsRecoverable()
    {
        var exception = new GatewayOperationException(
            "session-1",
            GatewayErrorCode.SessionNotFound,
            "Any diagnostic text");
        Assert.True(GatewayErrorClassifier.IsRecoverableSessionError(exception));
    }

    [Theory]
    [InlineData(GatewayErrorCode.Unknown)]
    [InlineData(GatewayErrorCode.ModelNotReady)]
    [InlineData(GatewayErrorCode.ModelNotLoaded)]
    [InlineData(GatewayErrorCode.ContextOverflow)]
    [InlineData(GatewayErrorCode.QueueFull)]
    [InlineData(GatewayErrorCode.UnsupportedOperation)]
    [InlineData(GatewayErrorCode.InvalidArgument)]
    [InlineData(GatewayErrorCode.InferenceFailed)]
    [InlineData(GatewayErrorCode.SessionMutationFailed)]
    public void IsRecoverableSessionError_GatewayOperationOtherErrorCodes_IsNotRecoverable(GatewayErrorCode code)
    {
        var exception = new GatewayOperationException("session-1", code, "Session 'x' was not found.");
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(exception));
    }

    [Theory]
    [InlineData("Session 'x' is not active.")]
    [InlineData("Session 'x' was not found.")]
    [InlineData("Gateway returned an unspecified inference error.")]
    public void IsRecoverableSessionError_PlainInvalidOperationException_IsNotRecoverable(string message)
    {
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(new InvalidOperationException(message)));
    }

    [Fact]
    public void IsRecoverableSessionError_ContextOverflow_IsNotRecoverable()
    {
        var exception = new ContextOverflowException("session-1", 4000, 200, 256, 4096);
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(exception));
    }

    [Fact]
    public void IsRecoverableSessionError_HubException_IsNotRecoverable()
    {
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(
            new HubException("ImageFileContent is not permitted on the remote plane.")));
    }

    [Fact]
    public void IsRecoverableSessionError_Cancellation_IsNotRecoverable()
    {
        Assert.False(GatewayErrorClassifier.IsRecoverableSessionError(new OperationCanceledException()));
    }

    [Fact]
    public void IsRecoverableSessionError_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => GatewayErrorClassifier.IsRecoverableSessionError(null!));
    }

    [Fact]
    public void IsTransientCapacityError_QueueFullException_IsTransient()
    {
        Assert.True(GatewayErrorClassifier.IsTransientCapacityError(new QueueFullException(64)));
    }

    [Fact]
    public void IsTransientCapacityError_GatewayOperationQueueFull_IsTransient()
    {
        var exception = new GatewayOperationException(
            "session-1",
            GatewayErrorCode.QueueFull,
            "Queue limit reached.");
        Assert.True(GatewayErrorClassifier.IsTransientCapacityError(exception));
    }

    [Fact]
    public void IsTransientCapacityError_GatewayOperationOtherCode_IsNotTransient()
    {
        var exception = new GatewayOperationException(
            "session-1",
            GatewayErrorCode.InferenceFailed,
            "Gateway queue is at maximum capacity (64).");
        Assert.False(GatewayErrorClassifier.IsTransientCapacityError(exception));
    }

    [Fact]
    public void IsTransientCapacityError_HubExceptionWithCapacityMarker_IsTransient()
    {
        Assert.True(GatewayErrorClassifier.IsTransientCapacityError(
            new HubException("Embedding generation failed: Gateway queue is at maximum capacity (64).")));
    }

    [Fact]
    public void IsTransientCapacityError_HubExceptionWithoutCapacityMarker_IsNotTransient()
    {
        Assert.False(GatewayErrorClassifier.IsTransientCapacityError(
            new HubException("Input text exceeds model context size.")));
    }

    [Fact]
    public void IsTransientCapacityError_SessionLoss_IsNotTransient()
    {
        Assert.False(GatewayErrorClassifier.IsTransientCapacityError(
            new GatewaySessionLostException("session-1", "prefix lost")));
    }

    [Fact]
    public void IsTransientCapacityError_Cancellation_IsNotTransient()
    {
        Assert.False(GatewayErrorClassifier.IsTransientCapacityError(new OperationCanceledException()));
    }

    [Fact]
    public void IsTransientCapacityError_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => GatewayErrorClassifier.IsTransientCapacityError(null!));
    }
}

